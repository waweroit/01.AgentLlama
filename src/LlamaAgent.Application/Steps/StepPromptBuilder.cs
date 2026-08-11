using System.Text.Json;
using LlamaAgent.Application.Agent;
using LlamaAgent.Application.Artifacts;
using LlamaAgent.Application.Dependencies;
using LlamaAgent.Application.Evidence;
using LlamaAgent.Application.Prompts;
using LlamaAgent.Application.Processes;
using LlamaAgent.Application.Requirements;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Application.Steps;

public interface IStepPromptBuilder
{
    Task<List<ChatMessage>> BuildAsync(
        ActiveTaskState state,
        PlanStep currentStep,
        IReadOnlyList<McpToolDescriptor> activeTools,
        CancellationToken cancellationToken,
        bool emergencyMode = false);
}

public sealed class StepPromptBuilder(
    PromptCatalog prompts,
    LlamaAgentSettings settings,
    IAgentStateStore stateStore,
    IRequirementService requirementService,
    IArtifactRegistry artifactRegistry,
    IEvidenceLedgerBuilder evidenceLedgerBuilder,
    IStepInstructionCatalog stepInstructionCatalog,
    IDependencyResearchPolicy dependencyResearchPolicy,
    IAppLogger logger,
    ISemanticMemoryStore? semanticMemoryStore = null,
    IProcessExecutionClassifier? processExecutionClassifier = null) : IStepPromptBuilder
{
    private readonly IProcessExecutionClassifier _processExecutionClassifier =
        processExecutionClassifier ?? new ProcessExecutionClassifier();
    private readonly EvidenceLedgerContextProjector _evidenceLedgerContextProjector = new();
    private readonly ArtifactStateContextProjector _artifactStateContextProjector = new();

    public async Task<List<ChatMessage>> BuildAsync(
        ActiveTaskState state,
        PlanStep currentStep,
        IReadOnlyList<McpToolDescriptor> activeTools,
        CancellationToken cancellationToken,
        bool emergencyMode = false)
    {
        var requirementContract = await requirementService.LoadOrExtractAsync(state, cancellationToken).ConfigureAwait(false);
        var knownEvidenceIds = await stateStore.LoadKnownEvidenceIdsAsync(
                state.Task.Id,
                currentStep.Id,
                cancellationToken)
            .ConfigureAwait(false);
        var toolOutcomes = await stateStore.LoadToolOutcomesAsync(
                state.Task.Id,
                cancellationToken)
            .ConfigureAwait(false);
        var currentArtifacts = await artifactRegistry.LoadCurrentAsync(
                state.Task.Id,
                cancellationToken)
            .ConfigureAwait(false);
        var dotNetProjectState = await artifactRegistry.LoadDotNetProjectStateAsync(
                state.Task.Id,
                cancellationToken)
            .ConfigureAwait(false);
        dotNetProjectState = _artifactStateContextProjector.Project(
            dotNetProjectState,
            emergencyMode
                ? Math.Min(settings.Context.ArtifactRegistryTokenBudget, 1200)
                : settings.Context.ArtifactRegistryTokenBudget);
        var evidenceLedger = _evidenceLedgerContextProjector.Project(
            evidenceLedgerBuilder.Build(
                toolOutcomes,
                state.Steps,
                currentArtifacts,
                knownEvidenceIds),
            currentStep,
            emergencyMode
                ? Math.Min(settings.Context.EvidenceLedgerTokenBudget, 1500)
                : settings.Context.EvidenceLedgerTokenBudget);

        var messages = new List<ChatMessage>
        {
            new("system", prompts.Read("agent-system.txt")),
            new("system", prompts.Read("step-executor.txt")),
            new("system", requirementService.BuildInstruction(requirementContract)),
            new("system", stepInstructionCatalog.BuildInstruction(currentStep)),
            new("system", "ARTIFACT REGISTRY STATE\n" + SerializeArtifactStateForStep(dotNetProjectState, currentStep)),
            new("system", "EVIDENCE LEDGER\n" + SerializeEvidenceLedgerForStep(evidenceLedger, currentStep))
        };

        if (emergencyMode)
        {
            messages.Add(new ChatMessage(
                "system",
                "EMERGENCY CONTEXT MODE\nThe runtime has already rolled over this step and rebuilt a minimal prompt. "
                + "Use the persisted artifact/evidence summaries and the highest-ranked tools only. "
                + "Do not repeat completed reads, searches, package additions, assembly inspections, or writes. "
                + "Perform the single missing state change or return a structured decision using existing evidence."));
        }

        if (RequiresNonBlockingProcessExecution(state, currentStep))
        {
            messages.Add(new ChatMessage(
                "system",
                "PROCESS EXECUTION POLICY\nThe current step involves a program that may wait for keyboard/input or otherwise remain running. "
                + "Do not use RunDotNetProject or RunExecutableWithOutputExpectation for that interactive launch because those tools wait for process exit and can block until timeout. "
                + "Prefer StartManagedProcess, then ReadManagedProcessOutput, WriteManagedProcessInput or SendManagedConsoleKey, WaitForManagedProcessExit, and final output verification. "
                + "ReadManagedProcessOutput is incremental: use fromOffset=0 only for the first read, then pass the exact nextOffset returned by the previous result. Keep maxChars at or below 8000; the runtime clamps larger chunks and automatically advances repeated zero-offset reads to prevent replaying the full process buffer. "
                + "Ordinary StartProcess is fire-and-forget and is insufficient when captured output, later input, or objective exit verification is required. "
                + "If the user explicitly requires sending input, completion requires objective tool evidence that input was delivered and the process reached the expected exit/state; waiting or timing out is not success."));
        }

        if (dependencyResearchPolicy.IsResearchStep(state, currentStep))
        {
            messages.Add(new ChatMessage("system", dependencyResearchPolicy.BuildInstruction(activeTools)));
            var researchContext = state.Task.NormalizedGoal + " " + currentStep.Title + " " + currentStep.Objective + " " + currentStep.SuccessCriteriaJson;
            if (ConcreteApiEvidencePolicy.RequiresConcreteApiUsageEvidence(researchContext))
            {
                messages.Add(new ChatMessage(
                    "system",
                    "CONCRETE API RESEARCH POLICY\n"
                    + "Package discovery is not enough for this step. inspect_nu_get_package_api normally returns discovery/best-effort metadata and does not prove exact types, members, signatures, or compatibility. "
                    + "Before implementation, require either a successful exact inspection of the real installed DLL with inspect_dot_net_assembly_public_api/metadata, or a successful minimal API compile probe. "
                    + "Use the canonical ProjectDirectory and ProjectFile from ARTIFACT REGISTRY STATE. Do not create or switch to an alternate production project. A temporary probe project may be used only inside ApiGrounding and must not replace the canonical project. "
                    + "When the assembly path is unknown, read the canonical project's obj/project.assets.json and use its packageFolders plus compile/runtime/runtimeTargets entries. ResolvedAssemblyPaths in ARTIFACT REGISTRY STATE are deterministic candidates and should be used instead of guessing paths. "
                    + "RejectedApiFacts are compiler-proven invalid or unresolved assumptions. Do not reuse or positively claim those symbols unless exact assembly inspection or a successful minimal compile probe explicitly proves them. "
                    + "If existing evidence only identifies a package/repository/version, refine the next action toward the installed assembly, exact public API members, or a minimal compile probe."));
            }
        }

        if (StepScopePolicy.IsProjectScaffoldStep(currentStep))
        {
            messages.Add(new ChatMessage(
                "system",
                "SCAFFOLDING STEP SCOPE\nThis step is only for creating or confirming the project scaffold. "
                + "Once tool evidence shows the project/csproj exists, stop recreating, listing, or inspecting the same scaffold and return a complete_step decision with the evidence id(s). "
                + "Dependency/API research and implementation belong to later steps unless the current step explicitly asks for them."));
        }

        var memoryContext = emergencyMode
            ? null
            : await BuildSemanticMemoryContextAsync(state, currentStep, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(memoryContext))
        {
            messages.Add(new ChatMessage("system", memoryContext));
        }

        messages.Add(new ChatMessage(
            "user",
            $"TASK\nGoal: {state.Task.NormalizedGoal}\nWorkspace: {state.Task.WorkspacePath}\nPlan version: {state.Plan.Version}\nSegment: {state.Plan.SegmentNumber}\nSegment goal: {state.Plan.SegmentGoal}\nFinal segment: {state.Plan.IsFinalSegment}\nNext planning hint: {state.Plan.NextPlanningHint ?? "-"}\n\nCURRENT STEP\nId: {currentStep.Id}\nKind: {currentStep.StepKind}\nSequence: {currentStep.Sequence}\nTitle: {currentStep.Title}\nObjective: {currentStep.Objective}\nSuccess criteria JSON: {currentStep.SuccessCriteriaJson}"));

        var recentMessages = emergencyMode
            ? state.RecentMessages
                .Where(message => message.Role == MessageRole.Internal)
                .TakeLast(1)
                .ToArray()
            : state.RecentMessages.TakeLast(settings.Context.RecentMessageLimit).ToArray();
        if (emergencyMode && recentMessages.Length == 0)
        {
            recentMessages = state.RecentMessages.TakeLast(2).ToArray();
        }

        foreach (var message in recentMessages)
        {
            var role = message.Role switch
            {
                MessageRole.System => "system",
                MessageRole.User => "user",
                MessageRole.Assistant => "assistant",
                MessageRole.Tool => "user",
                _ => "system"
            };
            messages.Add(new ChatMessage(role, message.Content));
        }

        return messages;
    }

    private static string SerializeArtifactStateForStep(
        DotNetProjectArtifactState state,
        PlanStep step)
    {
        var includeApiState = step.StepKind is PlanStepKind.ApiGrounding or PlanStepKind.Implement or PlanStepKind.Build;
        var compact = new
        {
            state.ProjectDirectory,
            state.ProjectFile,
            state.ProjectName,
            state.TargetFramework,
            state.EntrypointPath,
            PackageReferences = state.PackageReferences.Take(12),
            PackageApiMetadata = includeApiState ? state.PackageApiMetadata.Take(6) : [],
            ResolvedAssemblyPaths = includeApiState ? state.ResolvedAssemblyPaths.Take(12) : [],
            RejectedApiFacts = includeApiState ? state.RejectedApiFacts.Take(12) : [],
            state.NestedProject,
            state.SourceFingerprint,
            EvidenceRefs = state.EvidenceRefs.TakeLast(20)
        };
        return SerializeBounded(compact, 12000, "artifact registry");
    }

    private static string SerializeEvidenceLedgerForStep(
        EvidenceLedger ledger,
        PlanStep step)
    {
        var includeApiFacts = step.StepKind is PlanStepKind.ApiGrounding or PlanStepKind.Implement or PlanStepKind.Build;
        var includeResearch = step.StepKind is PlanStepKind.DependencyResearch or PlanStepKind.AddDependency or PlanStepKind.ApiGrounding;
        var compact = new
        {
            ledger.LatestSuccessfulBuild,
            ledger.LatestBuildFailure,
            ledger.CurrentSourceRevision,
            ledger.LatestRuntimeObservation,
            ledger.LatestRuntimeFailure,
            VerifiedApiFacts = includeApiFacts ? ledger.VerifiedApiFacts.Take(3) : [],
            PackageResearchFindings = includeResearch ? ledger.PackageResearchFindings.TakeLast(6) : [],
            RequirementViolations = ledger.RequirementViolations.TakeLast(6),
            RejectedArtifacts = ledger.RejectedArtifacts.TakeLast(6),
            RejectedStrategies = ledger.RejectedStrategies.TakeLast(6),
            OpenIssues = ledger.OpenIssues.TakeLast(8),
            KnownEvidenceIds = ledger.KnownEvidenceIds.TakeLast(40)
        };
        return SerializeBounded(compact, 18000, "evidence ledger");
    }

    private static string SerializeBounded(object value, int maximumCharacters, string label)
    {
        var json = JsonSerializer.Serialize(value, AgentJson.Options);
        if (json.Length <= maximumCharacters)
        {
            return json;
        }

        return JsonSerializer.Serialize(new
        {
            truncated = true,
            label,
            originalCharacters = json.Length,
            instruction = "The complete structured state remains persisted in SQLite. Use the included IDs and targeted MCP reads instead of requesting the entire history.",
            preview = json[..Math.Min(maximumCharacters - 512, json.Length)]
        }, AgentJson.Options);
    }

    private bool RequiresNonBlockingProcessExecution(ActiveTaskState state, PlanStep step)
    {
        var text = state.Task.NormalizedGoal + " " + step.Title + " " + step.Objective + " " + step.SuccessCriteriaJson;
        var kind = _processExecutionClassifier.Classify(step.StepKind, text, state.Task.NormalizedGoal);
        return _processExecutionClassifier.RequiresNonBlockingLaunch(kind)
               || RequiresExplicitProcessInput(text);
    }

    private static bool RequiresExplicitProcessInput(string text)
        => ContainsAny(
            text,
            "send input",
            "console input",
            "send key",
            "send a key",
            "key input",
            "console.readkey",
            "readkey",
            "keyboard",
            "keypress",
            "press key",
            "press a key",
            "stdin",
            "interactive");

    private async Task<string?> BuildSemanticMemoryContextAsync(
        ActiveTaskState state,
        PlanStep currentStep,
        CancellationToken cancellationToken)
    {
        if (semanticMemoryStore is null || settings.Context.SemanticMemoryTokenBudget <= 0)
        {
            return null;
        }

        try
        {
            var records = await semanticMemoryStore.LoadContextAsync(
                    state.Task.Id,
                    state.Task.WorkspacePath,
                    200,
                    cancellationToken)
                .ConfigureAwait(false);
            if (records.Count == 0)
            {
                return null;
            }

            var queryTokens = (state.Task.NormalizedGoal + " " + currentStep.Title + " " + currentStep.Objective)
                .Split([' ', '\t', '\r', '\n', '.', ',', ':', ';', '/', '\\', '-', '_', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
                .Select(token => token.ToLowerInvariant())
                .Where(token => token.Length >= 3)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var ranked = records
                .Select(record => new
                {
                    Record = record,
                    Score = (record.IsPinned ? 1000 : 0)
                            + record.Importance * 2
                            + (int)Math.Round(record.Confidence * 20)
                            + (string.Equals(record.Scope, "Task", StringComparison.OrdinalIgnoreCase) ? 40 : 0)
                            + (string.Equals(record.Scope, "Workspace", StringComparison.OrdinalIgnoreCase) ? 20 : 0)
                            + queryTokens.Count(token =>
                                record.MemoryKey.Contains(token, StringComparison.OrdinalIgnoreCase)
                                || record.Content.Contains(token, StringComparison.OrdinalIgnoreCase)
                                || record.TagsJson.Contains(token, StringComparison.OrdinalIgnoreCase)) * 25
                })
                .OrderByDescending(item => item.Score)
                .ThenByDescending(item => item.Record.UpdatedAt)
                .ToArray();

            var maximumCharacters = Math.Max(256, settings.Context.SemanticMemoryTokenBudget * 4);
            var builder = new System.Text.StringBuilder();
            builder.AppendLine("SEMANTIC MEMORY");
            builder.AppendLine("Use these persisted memories as context, not as proof that the current task step is complete. Prefer current tool evidence when reality conflicts with memory.");
            var included = 0;
            foreach (var item in ranked)
            {
                var record = item.Record;
                var content = TruncateForContext(record.Content, 1200);
                var line = $"- [{record.Scope}/{record.Category}] {record.MemoryKey}: {content}";
                if (builder.Length + line.Length + Environment.NewLine.Length > maximumCharacters)
                {
                    continue;
                }
                builder.AppendLine(line);
                included++;
            }
            return included == 0 ? null : builder.ToString().TrimEnd();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await logger.WriteAsync(
                AppLogLevel.Warning,
                "MEMORY",
                $"Semantic memory retrieval failed for task {state.Task.Id}: {ex.Message}. Execution continues without memory context.",
                ex,
                cancellationToken).ConfigureAwait(false);
            return null;
        }
    }

    private static string TruncateForContext(string value, int maximumLength)
        => value.Length <= maximumLength ? value : value[..maximumLength];

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}

