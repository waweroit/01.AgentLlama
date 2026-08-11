using System.Text.Json;
using LlamaAgent.Application.Tools;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class RefactoringV4ContractTests
{
    [Fact]
    public void ToolCallArgumentAdapter_AddsAgentVerbosityParameter_AndStripsItBeforeMcp()
    {
        var adapter = new ToolCallArgumentAdapter();
        var descriptor = NewTool(
            "local__read_text_file",
            "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"}},\"required\":[\"path\"]}",
            isReadOnly: true);

        var definition = adapter.BuildAgentFacingDefinition(descriptor);
        var prepared = adapter.Prepare(new LlmToolCall(
            "call-1",
            descriptor.StableName,
            "{\"path\":\"Program.cs\",\"response_format\":\"concise\"}"));

        Assert.Contains("response_format", definition.InputSchemaJson, StringComparison.Ordinal);
        Assert.Equal(ToolResponseFormat.Concise, prepared.ResponseFormat);
        Assert.Null(prepared.ValidationError);
        Assert.Contains("Program.cs", prepared.Call.ArgumentsJson, StringComparison.Ordinal);
        Assert.DoesNotContain("response_format", prepared.Call.ArgumentsJson, StringComparison.Ordinal);
    }

    [Fact]
    public void ToolCallArgumentAdapter_UsesIncrementalManagedProcessOutputAndBoundsChunkSize()
    {
        var adapter = new ToolCallArgumentAdapter();
        var descriptor = NewTool(
            "local__read_managed_process_output",
            "{\"type\":\"object\"}",
            isReadOnly: true);
        var first = adapter.Prepare(new LlmToolCall(
            "call-1",
            descriptor.StableName,
            "{\"sessionId\":\"managed-1\",\"fromOffset\":0,\"maxChars\":50000}"));

        using (var firstArguments = JsonDocument.Parse(first.Call.ArgumentsJson))
        {
            Assert.Equal(0, firstArguments.RootElement.GetProperty("fromOffset").GetInt64());
            Assert.Equal(8000, firstArguments.RootElement.GetProperty("maxChars").GetInt32());
        }
        Assert.Contains("bounded maxChars", first.AdaptationMessage, StringComparison.Ordinal);

        adapter.ObserveResult(
            first.Call,
            descriptor,
            new McpToolResult(
                descriptor.StableName,
                "{\"success\":true,\"nextOffset\":12695}",
                "{\"success\":true,\"nextOffset\":12695}",
                false,
                1));

        var second = adapter.Prepare(new LlmToolCall(
            "call-2",
            descriptor.StableName,
            "{\"sessionId\":\"managed-1\",\"fromOffset\":0,\"maxChars\":20000}"));
        using var secondArguments = JsonDocument.Parse(second.Call.ArgumentsJson);
        Assert.Equal(12695, secondArguments.RootElement.GetProperty("fromOffset").GetInt64());
        Assert.Equal(8000, secondArguments.RootElement.GetProperty("maxChars").GetInt32());
        Assert.Contains("advanced fromOffset", second.AdaptationMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ToolResultContextFormatter_ConciseModeKeepsEvidenceHeaders_AndTruncatesBody()
    {
        var formatter = new ToolResultContextFormatter();
        var result = new McpToolResult(
            "local__read_text_file",
            "first line\nsecond line with technical detail",
            "first line\nsecond line with technical detail",
            false,
            12);

        var formatted = formatter.Format(
            "tool-1",
            NewTool("local__read_text_file", "{\"type\":\"object\"}", isReadOnly: true),
            result,
            EvidenceTrustLevel.Observed,
            new ConstraintValidationResult(true, [], "Accepted."),
            ToolResponseFormat.Concise);

        Assert.Contains("EvidenceId: tool-1", formatted, StringComparison.Ordinal);
        Assert.Contains("Tool: local__read_text_file", formatted, StringComparison.Ordinal);
        Assert.Contains("Result summary: first line", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain("second line with technical detail", formatted, StringComparison.Ordinal);
    }

    [Fact]
    public void ToolTripwirePolicy_BlocksWorkspaceRootRecursiveDeleteWithRepairInstruction()
    {
        var workspace = @"C:\Temp\AgentWorkspace";
        var policy = new ToolTripwirePolicy();

        var violation = policy.GetViolation(
            NewState(workspace),
            NewStep(PlanStepKind.Cleanup),
            NewTool("local__run_power_shell", "{\"type\":\"object\"}", isReadOnly: false),
            "{\"command\":\"Remove-Item -LiteralPath 'C:\\\\Temp\\\\AgentWorkspace' -Recurse -Force\"}");

        Assert.NotNull(violation);
        Assert.Contains("TRIPWIRE", violation, StringComparison.Ordinal);
        Assert.Contains("Do not retry", violation, StringComparison.Ordinal);
        Assert.Contains("dedicated file operation tool", violation, StringComparison.Ordinal);
    }

    [Fact]
    public void ToolTripwirePolicy_AllowsRemovePackageFromProjectUnderDriveRootWorkspace()
    {
        var policy = new ToolTripwirePolicy();

        var violation = policy.GetViolation(
            NewState(@"C:\"),
            NewStep(PlanStepKind.AddDependency),
            NewTool("local__nu_get_remove_package", "{\"type\":\"object\"}", isReadOnly: false),
            "{\"projectPath\":\"C:\\\\Temp\\\\CpuTemperatureReader\\\\CpuTemperatureReader.csproj\",\"packageName\":\"LibreHardwareMonitorLib\"}");

        Assert.Null(violation);
    }

    [Fact]
    public void ToolTripwirePolicy_BlocksDeleteToolWhenTargetIsExactWorkspaceRoot()
    {
        var workspace = @"C:\Temp\AgentWorkspace";
        var policy = new ToolTripwirePolicy();

        var violation = policy.GetViolation(
            NewState(workspace),
            NewStep(PlanStepKind.Cleanup),
            NewTool("local__remove_directory", "{\"type\":\"object\"}", isReadOnly: false),
            "{\"path\":\"C:\\\\Temp\\\\AgentWorkspace\"}");

        Assert.NotNull(violation);
        Assert.Contains("workspace root", violation, StringComparison.Ordinal);
    }

    [Fact]
    public void ToolSelector_KeepsGenericSchemaBudgetWithinV4Range()
    {
        var state = NewState(@"C:\Temp\AgentWorkspace") with
        {
            Steps =
            [
                NewStep(PlanStepKind.Generic) with { Id = "step-1" },
                NewStep(PlanStepKind.Generic) with { Id = "step-2" }
            ]
        };
        var budget = new ToolSelector().DetermineToolSchemaBudget(state, NewStep(PlanStepKind.Generic));

        Assert.InRange(budget, 8, 12);
    }

    private static McpToolDescriptor NewTool(string stableName, string schema, bool isReadOnly)
        => new("local", stableName, stableName, "test tool", schema, isReadOnly, isReadOnly);

    private static ActiveTaskState NewState(string workspace)
        => new(
            new TaskRun(
                "task-1",
                "V4",
                "refactor runtime",
                "refactor runtime",
                workspace,
                TaskRunStatus.Running,
                DateTimeOffset.UtcNow),
            new Plan("plan-1", "task-1", 1, "refactor runtime", "Active", DateTimeOffset.UtcNow),
            [],
            "session-1",
            1,
            []);

    private static PlanStep NewStep(PlanStepKind kind)
        => new(
            "step-1",
            "plan-1",
            1,
            "Cleanup",
            "Remove only explicitly approved generated artifacts.",
            "[]",
            PlanStepStatus.Running,
            StepKind: kind);
}
