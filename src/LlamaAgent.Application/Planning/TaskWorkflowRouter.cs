using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Planning;

public enum TaskWorkflowKind
{
    DirectWorkflow,
    StructuredWorkflow,
    StructuredImplementationWorkflow,
    AgenticWorkflow
}

public sealed record TaskWorkflowRoute(
    TaskWorkflowKind Kind,
    string Reason,
    PlanDraft? DeterministicPlan = null);

public interface ITaskWorkflowRouter
{
    TaskWorkflowRoute Route(string goal);
}

public sealed class TaskWorkflowRouter : ITaskWorkflowRouter
{
    public TaskWorkflowRoute Route(string goal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);
        var normalized = Normalize(goal);

        if (TryCreateStructuredImplementationRoute(goal, normalized, out var implementationRoute))
        {
            return implementationRoute;
        }

        if (TryCreateCurrentInformationRoute(goal, normalized, out var currentInformationRoute))
        {
            return currentInformationRoute;
        }

        if (RequiresAgenticReasoning(normalized))
        {
            return Agentic("The goal includes implementation, diagnosis, research, refactoring, or another open-ended operation.");
        }

        var operations = DetectOperations(normalized);
        if (operations.Count == 0)
        {
            return Agentic("No conservative deterministic workflow matched the requested operation.");
        }

        if (operations.Count == 1)
        {
            var step = CreateStep(operations[0]);
            return new TaskWorkflowRoute(
                TaskWorkflowKind.DirectWorkflow,
                $"A single explicit {operations[0]} operation can be represented without an LLM planning call.",
                CreatePlan(
                    goal,
                    StampWorkflow([step], TaskWorkflowKind.DirectWorkflow),
                    "Direct deterministic workflow."));
        }

        if (operations.Count <= 3 && IsSupportedSequence(operations))
        {
            var steps = operations.Select(CreateStep).ToArray();
            return new TaskWorkflowRoute(
                TaskWorkflowKind.StructuredWorkflow,
                "The goal is a known deterministic sequence of explicit operations.",
                CreatePlan(
                    goal,
                    StampWorkflow(steps, TaskWorkflowKind.StructuredWorkflow),
                    "Structured deterministic workflow."));
        }

        return Agentic("The requested operation sequence is not safe to reduce to a deterministic workflow.");
    }

    private static bool TryCreateCurrentInformationRoute(
        string originalGoal,
        string normalizedGoal,
        out TaskWorkflowRoute route)
    {
        route = default!;
        if (!IsSimpleCurrentInformationLookup(normalizedGoal))
        {
            return false;
        }

        var step = new PlanStepDraft(
            "Retrieve current information from the web",
            "Use one selected web research/search tool to retrieve the requested current information from a reliable online source. Reuse the first sufficient result and do not repeat an identical query.",
            [
                "Persisted web research evidence contains the requested current value or status.",
                "The result includes the source context and any units, currency, timestamp, or market status required by the goal."
            ],
            PlanStepKind.WebResearch);
        route = new TaskWorkflowRoute(
            TaskWorkflowKind.DirectWorkflow,
            "The request is a bounded current-information lookup that can use one deterministic web-research step without an LLM planning call.",
            CreatePlan(
                originalGoal,
                StampWorkflow([step], TaskWorkflowKind.DirectWorkflow),
                "Direct current-information lookup workflow."));
        return true;
    }

    private static bool IsSimpleCurrentInformationLookup(string text)
    {
        if (ContainsAny(
                text,
                "analyze",
                "analyse",
                "compare",
                "stock forecast",
                "price forecast",
                "predict",
                "recommend",
                "should i buy",
                "should i sell",
                "investment advice",
                "valuation",
                "trend analysis",
                "why did"))
        {
            return false;
        }

        var hasFreshnessIntent = ContainsAny(
            text,
            "current",
            "latest",
            "live",
            "today",
            "right now",
            "real time",
            "real-time");
        var hasLookupSubject = ContainsAny(
            text,
            "stock price",
            "share price",
            "market price",
            "quote",
            "exchange rate",
            "currency rate",
            "weather",
            "weather forecast",
            "news",
            "score",
            "standings",
            "schedule",
            "release date",
            "current version",
            "service status",
            "outage");
        var hasLookupVerb = ContainsAny(
            text,
            "find",
            "get",
            "retrieve",
            "look up",
            "check",
            "what is",
            "how much",
            "show");

        return hasFreshnessIntent && hasLookupSubject && hasLookupVerb;
    }

    private static bool TryCreateStructuredImplementationRoute(
        string originalGoal,
        string normalizedGoal,
        out TaskWorkflowRoute route)
    {
        route = default!;
        if (!IsBoundedDotNetImplementation(normalizedGoal))
        {
            return false;
        }

        var requiresExternalDependency = RequiresExternalDependency(normalizedGoal);
        IReadOnlyList<PlanStepDraft> steps = requiresExternalDependency
            ?
            [
                new PlanStepDraft(
                    "Create or verify the canonical .NET console project",
                    "Create exactly one canonical .NET console project in the supplied workspace, or verify and reuse it when it already exists.",
                    [
                        "The canonical project file exists in the requested workspace.",
                        "The project targets the requested .NET framework."
                    ],
                    PlanStepKind.ScaffoldProject),
                new PlanStepDraft(
                    "Select the required external dependency",
                    "Research and select one maintained .NET package or supported platform API that can provide the requested external or hardware functionality. Prefer authoritative documentation and avoid unrelated alternatives once a viable dependency is selected.",
                    [
                        "The selected dependency is identified with authoritative package or documentation evidence.",
                        "The selected dependency is compatible with the target framework and requested runtime."
                    ],
                    PlanStepKind.DependencyResearch),
                new PlanStepDraft(
                    "Add the selected dependency",
                    "Add the selected package to the canonical project and verify the resulting PackageReference and restored project state.",
                    ["The selected dependency is present in the canonical project and restore succeeds."],
                    PlanStepKind.AddDependency),
                new PlanStepDraft(
                    "Ground the installed dependency API",
                    "Inspect the real installed assembly public API or complete a successful minimal compile probe. Establish the exact public types, members, signatures, enum values, interfaces and required call sequence before editing production code.",
                    [
                        "Persisted evidence proves the concrete installed API used by the implementation.",
                        "No implementation assumption relies only on package descriptions or model memory."
                    ],
                    PlanStepKind.ApiGrounding),
                new PlanStepDraft(
                    "Implement the requested application behavior",
                    "Implement the complete requested behavior in the canonical project using only grounded APIs and explicit task requirements.",
                    ["The source implements the requested behavior and preserves all explicit constraints."],
                    PlanStepKind.Implement),
                new PlanStepDraft(
                    "Build the application",
                    "Build the canonical project and correct any compiler errors without repeating already disproven API assumptions.",
                    ["The canonical project builds successfully with zero compiler errors."],
                    PlanStepKind.Build),
                new PlanStepDraft(
                    "Run and verify the application",
                    "Run the built application through the managed process workflow and capture objective output or process-state evidence for the requested runtime behavior.",
                    ["The requested runtime behavior is objectively observed from the built application."],
                    PlanStepKind.RuntimeVerify)
            ]
            :
            [
                new PlanStepDraft(
                    "Create or verify the canonical .NET console project",
                    "Create exactly one canonical .NET console project in the supplied workspace, or verify and reuse it when it already exists.",
                    ["The canonical project exists and targets the requested .NET framework."],
                    PlanStepKind.ScaffoldProject),
                new PlanStepDraft(
                    "Implement the requested application behavior",
                    "Implement the complete requested behavior in the canonical project using the .NET base class library and explicit task requirements.",
                    ["The source implements the requested behavior and preserves all explicit constraints."],
                    PlanStepKind.Implement),
                new PlanStepDraft(
                    "Build the application",
                    "Build the canonical project and correct any compiler errors.",
                    ["The canonical project builds successfully with zero compiler errors."],
                    PlanStepKind.Build),
                new PlanStepDraft(
                    "Run and verify the application",
                    "Run the built application through the managed process workflow and capture objective output or process-state evidence for the requested runtime behavior.",
                    ["The requested runtime behavior is objectively observed from the built application."],
                    PlanStepKind.RuntimeVerify)
            ];

        route = new TaskWorkflowRoute(
            TaskWorkflowKind.StructuredImplementationWorkflow,
            requiresExternalDependency
                ? "The request is a bounded single-project .NET implementation with a concrete external/hardware integration. Runtime can use a fixed scaffold -> dependency -> API grounding -> implementation -> build -> verification workflow."
                : "The request is a bounded single-project .NET implementation that can use a fixed scaffold -> implementation -> build -> verification workflow.",
            CreatePlan(
                originalGoal,
                StampWorkflow(steps, TaskWorkflowKind.StructuredImplementationWorkflow),
                "Structured implementation workflow generated deterministically by the runtime."));
        return true;
    }

    private static bool IsBoundedDotNetImplementation(string text)
        => ContainsAny(text, ".net", "dotnet", "c#", "csharp")
           && ContainsAny(
               text,
               "create application",
               "create an application",
               "create the application",
               "create a .net",
               "create program",
               "create a program",
               "create the program",
               "create project",
               "create a project",
               "create the project",
               "write a console application",
               "write a console app",
               "build a console application",
               "build a console app")
           && !ContainsAny(
               text,
               "refactor",
               "debug",
               "diagnose",
               "investigate",
               "analyze existing",
               "analyse existing",
               "architecture review",
               "multiple projects",
               "multi-project",
               "whole solution",
               "entire repository");

    private static bool RequiresExternalDependency(string text)
        => ContainsAny(
            text,
            "cpu temperature",
            "gpu temperature",
            "hardware temperature",
            "real temperature",
            "hardware monitor",
            "sensor",
            "serial port",
            "can bus",
            "database driver",
            "nuget package",
            "external library");
    private static TaskWorkflowRoute Agentic(string reason)
        => new(TaskWorkflowKind.AgenticWorkflow, reason);

    private static IReadOnlyList<PlanStepDraft> StampWorkflow(
        IReadOnlyList<PlanStepDraft> steps,
        TaskWorkflowKind kind)
        => steps
            .Select(step => step with
            {
                AllowedToolPhases = (step.AllowedToolPhases ?? [])
                    .Append("workflow:" + kind)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray()
            })
            .ToArray();

    private static PlanDraft CreatePlan(
        string goal,
        IReadOnlyList<PlanStepDraft> steps,
        string planningSummary)
        => new(
            goal.Trim(),
            steps,
            planningSummary,
            SegmentGoal: goal.Trim(),
            IsFinalSegment: true,
            NextPlanningHint: null,
            SegmentNumber: 1);

    private static PlanStepDraft CreateStep(WorkflowOperation operation)
        => operation switch
        {
            WorkflowOperation.Restore => new PlanStepDraft(
                "Restore dependencies",
                "Restore the project's declared dependencies in the supplied workspace.",
                ["The restore operation completes successfully and its persisted tool result reports no error."],
                PlanStepKind.AddDependency),
            WorkflowOperation.Build => new PlanStepDraft(
                "Build the project",
                "Build the requested project or solution in the supplied workspace.",
                ["The build command exits successfully with no compilation errors."],
                PlanStepKind.Build),
            WorkflowOperation.Test => new PlanStepDraft(
                "Run the test suite",
                "Run the requested automated tests and capture the complete result.",
                ["The test command exits successfully and reports no failed tests."],
                PlanStepKind.Build),
            WorkflowOperation.Run => new PlanStepDraft(
                "Run and observe the program",
                "Start the requested program using the appropriate managed or non-blocking process workflow and observe its output or state.",
                ["The process is started and the requested runtime behavior is observed through persisted tool evidence."],
                PlanStepKind.RuntimeVerify),
            WorkflowOperation.Inspect => new PlanStepDraft(
                "Inspect the requested state",
                "Read or inspect the explicitly requested files, directories, logs, project state, or artifacts without modifying them.",
                ["The requested state is returned from a read-only tool and summarized from persisted evidence."],
                PlanStepKind.ArtifactInspect),
            WorkflowOperation.AddDependency => new PlanStepDraft(
                "Add the requested dependency",
                "Add the explicitly named dependency and verify the resulting project dependency state.",
                ["The dependency operation succeeds and the project state confirms the requested dependency."],
                PlanStepKind.AddDependency),
            WorkflowOperation.Cleanup => new PlanStepDraft(
                "Perform the requested cleanup",
                "Perform the explicitly scoped cleanup operation and verify the resulting workspace state.",
                ["The requested cleanup completes and the affected path state is verified."],
                PlanStepKind.Cleanup),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null)
        };

    private static IReadOnlyList<WorkflowOperation> DetectOperations(string text)
    {
        var detected = new List<(int Position, WorkflowOperation Operation)>();
        AddFirst(detected, text, WorkflowOperation.Restore,
            "dotnet restore", "restore dependencies", "restore packages");
        AddFirst(detected, text, WorkflowOperation.Build,
            "dotnet build", "build solution", "build project", "compile project", "compile solution");
        AddFirst(detected, text, WorkflowOperation.Test,
            "dotnet test", "run tests", "run the tests", "execute tests");
        AddFirst(detected, text, WorkflowOperation.Run,
            "run the program", "run program", "start the program", "launch the program");
        AddFirst(detected, text, WorkflowOperation.Inspect,
            "read file", "read the file", "inspect file", "inspect logs", "check logs", "list files", "list directory", "show file");
        AddFirst(detected, text, WorkflowOperation.AddDependency,
            "dotnet add package", "add package", "add dependency");
        AddFirst(detected, text, WorkflowOperation.Cleanup,
            "delete temporary", "remove temporary", "clean output", "cleanup workspace");

        return detected
            .OrderBy(item => item.Position)
            .Select(item => item.Operation)
            .Distinct()
            .ToArray();
    }

    private static bool IsSupportedSequence(IReadOnlyList<WorkflowOperation> operations)
    {
        if (operations.Contains(WorkflowOperation.Inspect)
            || operations.Contains(WorkflowOperation.AddDependency)
            || operations.Contains(WorkflowOperation.Cleanup))
        {
            return false;
        }

        var allowedOrder = new Dictionary<WorkflowOperation, int>
        {
            [WorkflowOperation.Restore] = 0,
            [WorkflowOperation.Build] = 1,
            [WorkflowOperation.Test] = 2,
            [WorkflowOperation.Run] = 3
        };
        var positions = operations.Select(operation => allowedOrder[operation]).ToArray();
        return positions.SequenceEqual(positions.OrderBy(position => position));
    }

    private static bool RequiresAgenticReasoning(string text)
        => ContainsAny(
            text,
            "implement", "implementation", "create application", "create an application", "create the application",
            "create program", "create a program", "create the program", "create project", "create a project", "create the project",
            "write code", "modify code", "edit code", "change code", "add feature", "fix", "repair",
            "debug", "diagnose", "investigate", "analyze", "analyse", "refactor", "optimize",
            "research", "documentation", "find a package", "compare", "design", "architect");
    private static void AddFirst(
        ICollection<(int Position, WorkflowOperation Operation)> result,
        string text,
        WorkflowOperation operation,
        params string[] phrases)
    {
        var position = phrases
            .Select(phrase => text.IndexOf(phrase, StringComparison.Ordinal))
            .Where(index => index >= 0)
            .DefaultIfEmpty(-1)
            .Min();
        if (position >= 0)
        {
            result.Add((position, operation));
        }
    }

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.Ordinal));

    private static string Normalize(string value)
        => string.Join(' ', value
            .ToLowerInvariant()
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('\t', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private enum WorkflowOperation
    {
        Restore,
        Build,
        Test,
        Run,
        Inspect,
        AddDependency,
        Cleanup
    }
}

