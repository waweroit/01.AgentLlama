using LlamaAgent.Application.Agent;
using LlamaAgent.Application.Artifacts;
using LlamaAgent.Application.Dependencies;
using LlamaAgent.Application.Evidence;
using LlamaAgent.Application.Planning;
using LlamaAgent.Application.Processes;
using LlamaAgent.Application.Recovery;
using LlamaAgent.Application.Runtime;
using LlamaAgent.Application.Tools;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class RefactoringV3ContractTests
{
    [Fact]
    public void ParsePlan_reads_explicit_step_kind()
    {
        var plan = AgentResponseParser.ParsePlan("""
            {
              "goal": "Add package",
              "segmentGoal": "Dependency is added",
              "isFinalSegment": true,
              "steps": [
                {
                  "kind": "AddDependency",
                  "title": "Add LibreHardwareMonitorLib NuGet Package",
                  "objective": "Add the NuGet package and restore it",
                  "successCriteria": ["PackageReference exists"]
                }
              ]
            }
            """);

        Assert.Equal(PlanStepKind.AddDependency, plan.Steps[0].Kind);
    }

    [Fact]
    public void PlanStepKindClassifier_distinguishes_add_dependency_from_research()
    {
        var classifier = new PlanStepKindClassifier();

        var add = classifier.Classify(new PlanStepDraft(
            "Add LibreHardwareMonitorLib NuGet Package",
            "Add and restore the dependency",
            ["PackageReference exists"]));
        var research = classifier.Classify(new PlanStepDraft(
            "Research LibreHardwareMonitorLib API",
            "Inspect public API members",
            ["API members are verified"]));

        Assert.Equal(PlanStepKind.AddDependency, add);
        Assert.Equal(PlanStepKind.ApiGrounding, research);
    }

    [Fact]
    public void DependencyResearchPolicy_uses_step_kind_before_text_heuristics()
    {
        var policy = new DependencyResearchPolicy();
        var state = State("Add package goal");
        var addDependency = Step("Add package", PlanStepKind.AddDependency);
        var apiGrounding = Step("Add package", PlanStepKind.ApiGrounding);

        Assert.False(policy.IsResearchStep(state, addDependency));
        Assert.True(policy.IsResearchStep(state, apiGrounding));
    }

    [Fact]
    public void EvidenceLedgerBuilder_summarizes_build_and_open_issues()
    {
        var builder = new EvidenceLedgerBuilder();
        var ledger = builder.Build(
            [
                new RollingToolOutcome("tool-build", "step-1", "dotnet_build", "Completed", true, true, "Build succeeded", null, EvidenceTrustLevel.Verified),
                new RollingToolOutcome("tool-fail", "step-2", "dotnet_build", "Failed", true, true, null, "CS1061", EvidenceTrustLevel.Observed)
            ],
            [Step("Build", PlanStepKind.Build) with { Status = PlanStepStatus.Failed, LastError = "CS1061" }],
            [],
            []);

        Assert.Equal("tool-build", ledger.LatestSuccessfulBuild?.Id);
        Assert.Contains(ledger.OpenIssues, issue => issue.Contains("CS1061", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("tool-fail", ledger.KnownEvidenceIds);
    }

    [Fact]
    public void ArtifactRegistry_detector_extracts_dotnet_project_state()
    {
        var descriptor = new McpToolDescriptor("local", "inspect", "local__inspect_dot_net_project", "inspect", "{}", true, true);
        var result = new McpToolResult(
            descriptor.StableName,
            """
            C:\Temp\App\App.csproj
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="LibreHardwareMonitorLib" Version="0.9.6" /></ItemGroup>
            </Project>
            C:\Temp\App\Program.cs
            """,
            "project inspected",
            false,
            10);

        var artifacts = DotNetProjectArtifactDetector.Detect("task-1", descriptor, """{"path":"C:\\Temp\\App\\App.csproj"}""", result, "tool-1");

        var project = Assert.Single(artifacts, artifact => artifact.ArtifactType == "DotNetProject");
        Assert.Contains("net10.0", project.MetadataJson);
        Assert.Contains("Program.cs", project.MetadataJson);
        Assert.Contains("LibreHardwareMonitorLib", project.MetadataJson);
    }

    [Fact]
    public void EvidenceLedgerBuilder_surfaces_repeated_rejected_strategies()
    {
        var builder = new EvidenceLedgerBuilder();
        var ledger = builder.Build(
            [
                new RollingToolOutcome("tool-1", "step-1", "dotnet_build", "Failed", true, true, null, "CS1061 Foo.Bar"),
                new RollingToolOutcome("tool-2", "step-1", "dotnet_build", "Failed", true, true, null, "CS1061 Foo.Baz")
            ],
            [],
            [],
            []);

        Assert.NotEmpty(ledger.RejectedStrategies);
        Assert.Contains("CS1061", ledger.RejectedStrategies[0].Fingerprint);
    }

    [Fact]
    public void RecoveryCauseClassifier_does_not_replan_for_llm_or_mcp_unavailable()
    {
        var classifier = new RecoveryCauseClassifier();

        var llm = classifier.Classify("llama server unavailable");
        var mcp = classifier.Classify("MCP server disconnected");
        var api = classifier.Classify("CS1061 missing member");

        Assert.False(RecoveryCauseClassifier.ShouldReplan(llm));
        Assert.False(RecoveryCauseClassifier.ShouldReplan(mcp));
        Assert.True(RecoveryCauseClassifier.ShouldReplan(api));
        Assert.Equal(TaskRuntimePhase.WaitingForLlm, RecoveryCauseClassifier.MapToPhase(llm));
        Assert.Equal(TaskRuntimePhase.WaitingForMcp, RecoveryCauseClassifier.MapToPhase(mcp));
    }

    [Fact]
    public void RecoveryCauseClassifier_prioritizes_strategy_and_api_failures_over_model_wording()
    {
        var classifier = new RecoveryCauseClassifier();

        var repeatedStrategy = classifier.Classify(
            "Model repeated a rejected strategy fingerprint abc for 3 consecutive rounds.");
        var apiMismatch = classifier.Classify(
            "Unable to compile due to API incompatibility. Computer methods Initialize() and Update() are not available in the version being used.");
        var invalidResponse = classifier.Classify(
            "The primary model must emit a native tool_call or one structured decision JSON object.");

        Assert.Equal(RecoveryCause.RepeatedStrategyFailure, repeatedStrategy);
        Assert.Equal(RecoveryCause.DependencyApiMismatch, apiMismatch);
        Assert.Equal(RecoveryCause.LlmInvalidResponse, invalidResponse);
        Assert.True(RecoveryCauseClassifier.ShouldReplan(repeatedStrategy));
        Assert.True(RecoveryCauseClassifier.ShouldReplan(apiMismatch));
        Assert.NotEqual(TaskRuntimePhase.WaitingForLlm, RecoveryCauseClassifier.MapToPhase(repeatedStrategy));
    }

    [Theory]
    [InlineData(RecoveryCause.DependencyApiMismatch)]
    [InlineData(RecoveryCause.RepeatedNoOp)]
    public void AutomaticRecoveryService_immediately_replans_for_structural_strategy_failures(RecoveryCause cause)
    {
        Assert.True(AutomaticRecoveryService.RequiresImmediateStrategyShift(cause));
    }

    [Fact]
    public void AutomaticRecoveryService_repeated_strategy_uses_the_configured_replan_threshold()
    {
        Assert.False(AutomaticRecoveryService.RequiresImmediateStrategyShift(RecoveryCause.RepeatedStrategyFailure));
    }

    [Fact]
    public void RecoverySegmentPolicy_invalidates_and_rebuilds_the_entire_api_mismatch_segment()
    {
        var task = new TaskRun(
            "task-1",
            "CPU reader",
            "Read CPU temperature",
            "Read CPU temperature",
            @"C:\Temp\CpuReader",
            TaskRunStatus.Recovering,
            DateTimeOffset.UtcNow,
            ActivePlanId: "plan-2");
        var plan = new Plan(
            "plan-2",
            "task-1",
            2,
            task.OriginalGoal,
            "Active",
            DateTimeOffset.UtcNow,
            SegmentNumber: 2,
            IsFinalSegment: false);
        var implementation = new PlanStep(
            "step-implement",
            plan.Id,
            1,
            "Implement temperature reading",
            "Write the source code",
            """["Source is implemented"]""",
            PlanStepStatus.Completed,
            ResultSummary: "Source was written",
            StepKind: PlanStepKind.Implement);
        var build = new PlanStep(
            "step-build",
            plan.Id,
            2,
            "Build",
            "Build the project",
            """["Build succeeds"]""",
            PlanStepStatus.Blocked,
            LastError: "CS1061 missing member",
            StepKind: PlanStepKind.Build);
        var runtime = new PlanStep(
            "step-runtime",
            plan.Id,
            3,
            "Runtime verify",
            "Run and observe real CPU temperature",
            """["Runtime output is observed"]""",
            PlanStepStatus.Pending,
            StepKind: PlanStepKind.RuntimeVerify);
        var state = new ActiveTaskState(task, plan, [implementation, build, runtime], "session-1", 1, []);
        var snapshot = new RollingProgressSnapshot(
            task.Id,
            task.OriginalGoal,
            task.WorkspacePath,
            0,
            2,
            [
                new RollingProgressStep(2, 2, 1, implementation.Title, implementation.Objective, "Completed", implementation.ResultSummary, [], null),
                new RollingProgressStep(2, 2, 2, build.Title, build.Objective, "Blocked", null, [], build.LastError),
                new RollingProgressStep(2, 2, 3, runtime.Title, runtime.Objective, "Pending", null, [], null)
            ],
            [],
            [],
            null,
            DateTimeOffset.UtcNow);

        var prepared = RecoverySegmentPolicy.PrepareSnapshot(
            state,
            snapshot,
            RecoveryCause.DependencyApiMismatch,
            build.LastError!);
        var normalized = RecoverySegmentPolicy.NormalizeReplacementPlan(
            state,
            new PlanDraft(
                task.OriginalGoal,
                [new PlanStepDraft("Build again", "Build", ["Build succeeds"], PlanStepKind.Build)],
                SegmentNumber: 2,
                IsFinalSegment: false,
                NextPlanningHint: "Verify remaining requirements"),
            RecoveryCause.DependencyApiMismatch,
            build.LastError!);

        Assert.All(prepared.Steps.Where(step => step.PlanVersion == 2), step => Assert.Equal("InvalidatedByRecovery", step.Status));
        Assert.Equal(
            [PlanStepKind.ApiGrounding, PlanStepKind.Implement, PlanStepKind.Build, PlanStepKind.RuntimeVerify],
            normalized.Steps.Select(step => step.Kind).ToArray());
        Assert.Contains(
            RecoverySegmentPolicy.RequiredWebGroundingMarker,
            normalized.Steps[0].Objective,
            StringComparison.OrdinalIgnoreCase);
        Assert.Empty(RecoverySegmentPolicy.ValidateReplacementPlan(
            state,
            normalized,
            RecoveryCause.DependencyApiMismatch));
    }

    [Fact]
    public void RecoverySegmentPolicy_refines_repeated_build_strategy_only_for_api_mismatch_evidence()
    {
        var build = Step("Build", PlanStepKind.Build) with { Id = "step-build" };
        var apiSnapshot = new RollingProgressSnapshot(
            "task-1",
            "goal",
            @"C:\Temp",
            0,
            1,
            [],
            [new RollingToolOutcome("tool-1", build.Id, "dotnet_build", "Failed", true, true, null, "CS1061 missing member")],
            [],
            null,
            DateTimeOffset.UtcNow);
        var syntaxSnapshot = apiSnapshot with
        {
            ToolOutcomes = [new RollingToolOutcome("tool-2", build.Id, "dotnet_build", "Failed", true, true, null, "CS1002 ; expected")]
        };

        Assert.Equal(
            RecoveryCause.DependencyApiMismatch,
            RecoverySegmentPolicy.RefineCauseFromEvidence(
                RecoveryCause.RepeatedStrategyFailure,
                build,
                apiSnapshot));
        Assert.Equal(
            RecoveryCause.CompilerFailure,
            RecoverySegmentPolicy.RefineCauseFromEvidence(
                RecoveryCause.CompilerFailure,
                build,
                syntaxSnapshot));
    }

    [Fact]
    public void Recovery_api_grounding_requires_web_evidence_before_completion()
    {
        var policy = new DependencyResearchPolicy();
        var state = State("Use an unfamiliar dependency API");
        var step = Step("Ground API", PlanStepKind.ApiGrounding) with
        {
            Objective = RecoverySegmentPolicy.RequiredWebGroundingMarker + ". Verify public API members and signatures."
        };
        var assemblyOnly = new RollingToolOutcome(
            "tool-api",
            step.Id,
            "local__inspect_dot_net_assembly_public_api",
            "Completed",
            true,
            true,
            "{\"isManaged\":true,\"assembly\":{\"name\":\"Contoso.SensorSdk\"},\"inspection\":{\"totalMatchingTypes\":2},\"types\":[{\"fullName\":\"Contoso.Computer\",\"kind\":\"Class\",\"members\":[{\"memberKind\":\"Method\",\"signature\":\"void Open()\"}]}]}",
            null);
        var web = new RollingToolOutcome(
            "tool-web",
            step.Id,
            "local__web_open_url",
            "Completed",
            true,
            true,
            "Official dependency documentation and repository example opened",
            null);

        var missingWeb = policy.GetCompletionValidationError(state, step, [assemblyOnly]);
        var complete = policy.GetCompletionValidationError(state, step, [web, assemblyOnly]);

        Assert.Contains("requires persisted MCP web/search/open_url evidence", missingWeb);
        Assert.Null(complete);
    }

    [Fact]
    public void StrategyFailureTracker_fingerprint_changes_with_step_kind()
    {
        var tracker = new StrategyFailureTracker();
        var build = Step("Build", PlanStepKind.Build);
        var grounding = Step("Build", PlanStepKind.ApiGrounding);

        var first = tracker.CreateFingerprint(build, "dotnet_build", """{"command":"dotnet build C:\\Temp\\App\\App.csproj"}""", "CS1061");
        var second = tracker.CreateFingerprint(grounding, "dotnet_build", """{"command":"dotnet build C:\\Temp\\App\\App.csproj"}""", "CS1061");

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void StrategyFailureTracker_collapses_equivalent_build_wrappers()
    {
        var tracker = new StrategyFailureTracker();
        var build = Step("Build", PlanStepKind.Build);
        const string error = "CS1061: Computer does not contain a definition for Initialize";

        var direct = tracker.CreateFingerprint(
            build,
            "local__dotnet_build",
            """{"command":"dotnet build C:\\Temp\\App\\App.csproj -c Debug"}""",
            error);
        var shell = tracker.CreateFingerprint(
            build,
            "local__run_cmd",
            """{"command":"dotnet build C:\\Temp\\App\\App.csproj -c Debug","workingDirectory":"C:\\Temp\\App"}""",
            error);

        Assert.Equal(direct, shell);
    }

    [Fact]
    public void RuntimeTraceExporter_calculates_eval_metrics()
    {
        var exporter = new RuntimeTraceExporter();
        var events = new[]
        {
            new TaskRuntimeEvent(TaskRuntimeEventType.TaskStarted, "task-1"),
            new TaskRuntimeEvent(TaskRuntimeEventType.ToolRequested, "task-1", Message: "tokens=12"),
            new TaskRuntimeEvent(TaskRuntimeEventType.DecisionRejected, "task-1", Message: "repeated identical tool call"),
            new TaskRuntimeEvent(TaskRuntimeEventType.RecoveryStarted, "task-1", Phase: TaskRuntimePhase.Recovering, Message: "RecoveryCause=DependencyApiMismatch"),
            new TaskRuntimeEvent(TaskRuntimeEventType.TaskCompleted, "task-1")
        };

        var metrics = exporter.CalculateMetrics(events);

        Assert.Equal(1, metrics.TaskCompletionRate);
        Assert.Equal(1, metrics.ToolCallCount);
        Assert.Equal(1, metrics.InvalidDecisionCount);
        Assert.Equal(12, metrics.PromptTokenUsage);
        Assert.Equal(1, metrics.RecoveryCountByCause[RecoveryCause.DependencyApiMismatch]);
    }

    [Fact]
    public void RuntimeEvalSuite_contains_v3_acceptance_scenarios()
    {
        var suite = new RuntimeEvalSuite();

        Assert.Contains(suite.Scenarios, scenario => scenario.Id == "nested-project-recovery");
        Assert.Contains(suite.Scenarios, scenario => scenario.Id == "unavailable-infrastructure");
        Assert.True(suite.Scenarios.Count >= 10);
    }

    [Fact]
    public void ContextWindowManager_compresses_messages_without_nesting_continuation_packets()
    {
        var manager = new ContextWindowManager(new LlamaAgentSettings());
        var messages = Enumerable.Range(1, 12)
            .Select(index => new ChatMessage(index == 1 ? "system" : "user", index == 5 ? "CONTINUATION PACKET\n{}" : $"message {index}"))
            .ToArray();

        var compressed = manager.CompressContextMessages(messages, recentMessageCount: 4);
        var bounded = manager.BuildBoundedRecentMessages(messages);

        Assert.Contains(compressed, message => message.Content.StartsWith("COMPRESSED PRIOR CONTEXT", StringComparison.Ordinal));
        Assert.DoesNotContain(bounded, message => message.Content.StartsWith("CONTINUATION PACKET", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ToolPermissionCoordinator_remembers_allow_for_task()
    {
        var permission = new FakePermissionService();
        var coordinator = new ToolPermissionCoordinator(permission);
        var tool = new McpToolDescriptor("local", "write", "local__write_text_file", "write", "{}", false, false);

        var first = await coordinator.ResolveAsync("task-1", "step-1", tool, "{}", CancellationToken.None);
        var second = await coordinator.ResolveAsync("task-1", "step-2", tool, "{}", CancellationToken.None);

        Assert.Equal(ToolPermissionDecision.AllowForTask, first);
        Assert.Equal(ToolPermissionDecision.AllowOnce, second);
        Assert.Equal(1, permission.RequestCount);
    }

    [Fact]
    public void ToolSelector_prefers_build_tools_for_build_step()
    {
        var selector = new ToolSelector();
        var state = State("Build the .NET project");
        var step = Step("Build project", PlanStepKind.Build);
        var tools = new[]
        {
            new McpToolDescriptor("local", "search", "local__search_web", "search", "{}", true, true),
            new McpToolDescriptor("local", "build", "local__dotnet_build", "build", "{}", true, true)
        };

        var selected = selector.SelectRelevantTools(state, step, tools);

        Assert.Equal("local__dotnet_build", selected[0].StableName);
    }

    [Fact]
    public void ToolSelector_prefers_duckduckgo_and_page_extraction_for_dependency_research()
    {
        var selector = new ToolSelector();
        var state = State("Research a NuGet package and API documentation for CPU temperature.");
        var step = Step("Research CPU temperature package", PlanStepKind.DependencyResearch);
        var tools = new[]
        {
            new McpToolDescriptor("local", "Google", "local__web_search_google", "Google search", "{}", true, true),
            new McpToolDescriptor("local", "DuckDuckGo", "local__web_search_duck_duck_go", "DuckDuckGo search", "{}", true, true),
            new McpToolDescriptor("local", "OpenUrl", "local__web_open_url", "Open URL and extract main text", "{}", true, true),
            new McpToolDescriptor("local", "ExtractLinks", "local__web_extract_links", "Extract page links", "{}", true, true),
            new McpToolDescriptor("local", "ResearchParallel", "local__web_research_parallel", "Search and extract pages", "{}", true, true),
            new McpToolDescriptor("local", "SearchNuGet", "local__search_nu_get", "Search NuGet", "{}", true, true),
            new McpToolDescriptor("local", "ReadFile", "local__read_text_file", "Read file", "{}", true, true)
        };

        var selected = selector.SelectRelevantTools(state, step, tools);
        var selectedNames = selected.Select(tool => tool.StableName).ToArray();

        Assert.Equal("local__web_search_duck_duck_go", selectedNames[0]);
        Assert.Contains("local__web_open_url", selectedNames);
        Assert.Contains("local__web_extract_links", selectedNames);
        Assert.Contains("local__web_research_parallel", selectedNames);
        Assert.Contains("local__search_nu_get", selectedNames);
        Assert.DoesNotContain("local__web_search_google", selectedNames);
    }

    [Fact]
    public void BlockerValidator_rejects_unknown_evidence_reference()
    {
        var validator = new LlamaAgent.Application.Decisions.BlockerValidator();
        var decision = new AgentDecisionResponse(
            AgentControlDecision.Blocked,
            "blocked",
            null,
            null,
            [],
            new BlockerReport("missing_dependency", ["tool-missing"], ["searched package cache"]));

        var error = validator.Validate(decision, ["tool-known"]);

        Assert.Contains("Unknown blocker evidence", error);
    }

    [Fact]
    public void DecisionRepairPromptBuilder_includes_known_evidence_in_completion_repair()
    {
        var builder = new LlamaAgent.Application.Decisions.DecisionRepairPromptBuilder();

        var prompt = builder.BuildEvidenceRepairInstruction("Unknown evidence reference.", ["tool-1"]);

        Assert.Contains("tool-1", prompt);
        Assert.Contains("Unknown evidence reference.", prompt);
    }

    [Fact]
    public void ProcessExecutionPolicy_rejects_shell_wrapped_start_process()
    {
        var state = State("Run a finite command");
        var step = Step("Cleanup", PlanStepKind.Cleanup);
        var startProcess = new McpToolDescriptor("local", "start", "local__start_process", "start", "{}", false, false);
        var deleteTool = new McpToolDescriptor("local", "delete", "local__delete_path", "delete", "{}", false, false);

        var violation = ProcessExecutionPolicy.GetViolation(
            state,
            step,
            startProcess,
            """{"fileName":"cmd.exe","arguments":"/c rmdir C:\\Temp\\App /s /q"}""",
            [startProcess, deleteTool]);

        Assert.Contains("must not wrap a shell deletion command", violation);
    }

    [Fact]
    public void PlanningService_rejects_plan_revision_using_forbidden_mechanism()
    {
        var service = new PlanningService();
        var contract = new TaskRequirementContract(
            RequiredArtifacts: [],
            RequiredBehaviors: [],
            ForbiddenMechanisms:
            [
                new ForbiddenMechanism(
                    "forbidden-random",
                    "Do not use random values.",
                    ["Random"])
            ],
            RuntimeAssertions: [],
            RequiredEvidence: [],
            RequiredFinalReportFields: []);
        var plan = new PlanDraft(
            "Create measured values",
            [
                new PlanStepDraft(
                    "Generate values",
                    "Use Random to simulate sensor values",
                    ["Values are displayed"],
                    PlanStepKind.Implement),
                new PlanStepDraft(
                    "Avoid forbidden mechanism",
                    "Do not use Random in production data path",
                    ["No random source is used"],
                    PlanStepKind.Cleanup)
            ]);

        var error = service.GetConstraintValidationError(contract, plan);

        Assert.Contains("forbidden mechanism 'Random'", error);
    }

    private static ActiveTaskState State(string goal)
        => new(
            new TaskRun("task-1", "title", goal, goal, @"C:\Temp", TaskRunStatus.Running, DateTimeOffset.UtcNow),
            new Plan("plan-1", "task-1", 1, goal, "Active", DateTimeOffset.UtcNow),
            [],
            "session-1",
            1,
            []);

    private static PlanStep Step(string title, PlanStepKind kind)
        => new(
            "step-1",
            "plan-1",
            1,
            title,
            title,
            """["done"]""",
            PlanStepStatus.Running,
            StepKind: kind);

    private sealed class FakePermissionService : IToolPermissionService
    {
        public int RequestCount { get; private set; }

        public Task<ToolPermissionDecision> RequestAsync(
            ToolPermissionRequest request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(ToolPermissionDecision.AllowForTask);
        }
    }
}
