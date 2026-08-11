using System.Text.Json;
using LlamaAgent.Application.Dependencies;
using LlamaAgent.Application.Planning;
using LlamaAgent.Application.Steps;
using LlamaAgent.Application.Tools;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class Bh1750ScenarioRegressionTests
{
    [Fact]
    public void Classifier_NormalizesDeclaredApiGroundingForLocalStm32SourceInspection()
    {
        var step = NewInspectionStep();

        var kind = new PlanStepKindClassifier().Classify(step);

        Assert.Equal(PlanStepKind.ArtifactInspect, kind);
    }

    [Fact]
    public void PlanningService_PersistsLocalStm32InspectionAsArtifactInspect()
    {
        var source = NewInspectionStep();
        var draft = new PlanDraft(
            "Integrate BH1750 into the FreeRTOS task.",
            [new PlanStepDraft(
                source.Title,
                source.Objective,
                JsonSerializer.Deserialize<string[]>(source.SuccessCriteriaJson)!,
                PlanStepKind.ApiGrounding)]);

        var prepared = new PlanningService().PreparePlanDraft(
            draft,
            expectedSegmentNumber: 1,
            progressSnapshotJson: null,
            PlanningMode.FullPlan,
            rollingHorizonMaxSteps: 3);

        Assert.Equal(PlanStepKind.ArtifactInspect, prepared.Steps[0].Kind);
    }

    [Fact]
    public void DependencyResearchPolicy_DoesNotApplyDotNetApiEvidenceGateToLocalStm32Inspection()
    {
        var step = NewInspectionStep();
        var policy = new DependencyResearchPolicy();

        Assert.False(policy.IsResearchStep(NewState(step), step));
    }

    [Fact]
    public void DeterministicCompletion_ReusesPersistedReadsFromEarlierSegment()
    {
        var step = NewInspectionStep();
        var attempts = new[]
        {
            CompletedRead(
                "tool-i2c",
                @"C:\Work\Core\Inc\i2c.h",
                "extern I2C_HandleTypeDef hi2c1;"),
            CompletedRead(
                "tool-freertos",
                @"C:\Work\Core\Src\freertos.c",
                "void StartDefaultTask(void *argument); void SendToUSB(uint8_t *buffer, uint16_t length); CDC_Transmit_FS(buffer, length);")
        };

        var completion = DeterministicStepCompletionPolicy.Evaluate(step, attempts);

        Assert.NotNull(completion);
        Assert.Contains("tool-i2c", completion.EvidenceIds);
        Assert.Contains("tool-freertos", completion.EvidenceIds);
    }

    [Fact]
    public void DeterministicCompletion_DoesNotReuseReadAfterTheSameFileWasModified()
    {
        var step = new PlanStep(
            "step-1",
            "plan-1",
            1,
            "Inspect freertos.c",
            @"Read C:\Work\Core\Src\freertos.c and locate StartDefaultTask.",
            "[\"freertos.c content is retrieved and StartDefaultTask is identified.\"]",
            PlanStepStatus.Running,
            StepKind: PlanStepKind.ArtifactInspect);
        var attempts = new[]
        {
            CompletedRead(
                "tool-read",
                @"C:\Work\Core\Src\freertos.c",
                "void StartDefaultTask(void *argument);"),
            new ToolAttemptSummary(
                "tool-write",
                "step-old",
                "local__write_text_file",
                "{\"path\":\"C:\\\\Work\\\\Core\\\\Src\\\\freertos.c\",\"content\":\"changed\"}",
                "Completed",
                null,
                "Accepted",
                "Wrote file.")
        };

        var completion = DeterministicStepCompletionPolicy.Evaluate(step, attempts);

        Assert.Null(completion);
    }

    [Fact]
    public void NewlineNormalizer_ReusesReportedCrlfForLaterReplacementOnTheSameFile()
    {
        var path = @"C:\Work\Core\Src\freertos.c";
        var priorFailure = new ToolAttemptSummary(
            "tool-failed-replace",
            "step-old",
            "local__replace_text_in_file",
            JsonSerializer.Serialize(new { path, oldText = "a\nb", newText = "a\nc" }),
            "Failed",
            "TEXT_NOT_FOUND",
            "Accepted",
            "{\"success\":false,\"detectedNewLine\":\"CRLF\",\"hint\":\"Newline mismatch detected\"}");
        var call = new LlmToolCall(
            "call-1",
            "local__replace_text_in_file",
            JsonSerializer.Serialize(new
            {
                path,
                oldText = "line1\nline2",
                newText = "line1\ninserted\nline2"
            }));

        var normalized = ToolCallNewlineNormalizer.NormalizeFromPriorEvidence(
            call,
            [priorFailure],
            out var reason);

        using var document = JsonDocument.Parse(normalized.ArgumentsJson);
        Assert.Equal("line1\r\nline2", document.RootElement.GetProperty("oldText").GetString());
        Assert.Equal("line1\r\ninserted\r\nline2", document.RootElement.GetProperty("newText").GetString());
        Assert.Contains("CRLF", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ToolSelector_PrioritizesDirectFileReadOverEntryPointDiscovery()
    {
        var step = NewInspectionStep();
        var tools = new[]
        {
            new McpToolDescriptor(
                "local",
                "detect-entry",
                "local__detect_entry_point",
                "Detect a project entry point.",
                "{}",
                true,
                true,
                ["project.inspect"]),
            new McpToolDescriptor(
                "local",
                "read-file",
                "local__read_text_file",
                "Read a UTF-8 source file.",
                "{}",
                true,
                true,
                ["filesystem.read"])
        };

        var selected = new ToolSelector().SelectRelevantTools(NewState(step), step, tools);

        Assert.Equal("local__read_text_file", selected[0].StableName);
    }

    [Fact]
    public void ToolSelector_PrioritizesSpecializedStm32BuildTool()
    {
        var step = new PlanStep(
            "step-build",
            "plan-1",
            2,
            "Build STM32 project",
            @"Build the STM32CubeIDE firmware project in C:\Work and verify the generated ELF.",
            "[\"STM32 build exits with code 0.\"]",
            PlanStepStatus.Running,
            StepKind: PlanStepKind.Build);
        var tools = new[]
        {
            new McpToolDescriptor(
                "local",
                "cmd",
                "local__run_cmd",
                "Run an arbitrary command.",
                "{}",
                false,
                true,
                ["command.execute"]),
            new McpToolDescriptor(
                "local",
                "stm32-build",
                "local__build_stm32_project",
                "Build STM32 project and resolve CubeIDE toolchain.",
                "{}",
                false,
                true,
                ["source.compile"])
        };

        var selected = new ToolSelector().SelectRelevantTools(NewState(step), step, tools);

        Assert.Equal("local__build_stm32_project", selected[0].StableName);
    }

    private static PlanStep NewInspectionStep()
        => new(
            "step-inspect",
            "plan-1",
            1,
            "Inspect freertos.c and i2c.h for integration points",
            @"Read C:\Work\Core\Src\freertos.c to locate StartDefaultTask and the USB CDC transmission function. Read C:\Work\Core\Inc\i2c.h to identify the I2C handle variable name.",
            "[\"freertos.c content is retrieved and StartDefaultTask is identified.\",\"i2c.h content is retrieved and hi2c1 is identified.\",\"USB CDC transmit function name is identified.\"]",
            PlanStepStatus.Running,
            StepKind: PlanStepKind.ApiGrounding);

    private static ToolAttemptSummary CompletedRead(string id, string path, string content)
        => new(
            id,
            "step-old",
            "local__read_text_file",
            JsonSerializer.Serialize(new { path }),
            "Completed",
            null,
            "Accepted",
            JsonSerializer.Serialize(new { path, content }));

    private static ActiveTaskState NewState(PlanStep step)
    {
        var task = new TaskRun(
            "task-1",
            "BH1750",
            "Integrate BH1750 into the STM32 FreeRTOS project.",
            "Integrate BH1750 into the STM32 FreeRTOS project.",
            @"C:\Work",
            TaskRunStatus.Running,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            ActivePlanId: "plan-1",
            ActiveSessionId: "session-1");
        var plan = new Plan(
            "plan-1",
            task.Id,
            1,
            task.OriginalGoal,
            "Active",
            DateTimeOffset.UtcNow,
            SegmentNumber: 1,
            SegmentGoal: task.OriginalGoal,
            IsFinalSegment: true);
        return new ActiveTaskState(task, plan, [step], "session-1", 1, []);
    }
}
