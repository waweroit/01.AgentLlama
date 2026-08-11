using LlamaAgent.Application.Steps;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class SuccessfulToolCallLoopPolicyTests
{
    [Fact]
    public void GetViolation_RejectsRepeatedSuccessfulBuildWithoutInterveningMutation()
    {
        var step = NewStep(PlanStepKind.Build);
        var attempts = new[]
        {
            Completed(
                "build-1",
                "local__run_cmd",
                """{"command":"dotnet build","workingDirectory":"C:\\Work\\App"}""",
                """{"exitCode":0,"stdOut":"Build succeeded."}""")
        };

        var violation = SuccessfulToolCallLoopPolicy.GetViolation(
            step,
            Tool("local__run_cmd"),
            """{"command":"dotnet build","workingDirectory":"C:\\Work\\App"}""",
            attempts);

        Assert.NotNull(violation);
        Assert.Contains("no state change", violation, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("build-1", violation, StringComparison.Ordinal);
    }

    [Fact]
    public void GetViolation_RejectsEquivalentBuildWrapperWithoutInterveningMutation()
    {
        var step = NewStep(PlanStepKind.Build);
        var attempts = new[]
        {
            Completed(
                "build-1",
                "local__dotnet_build",
                """{"projectPath":"C:\\Work\\App\\App.csproj"}""",
                "Build succeeded.")
        };

        var violation = SuccessfulToolCallLoopPolicy.GetViolation(
            step,
            Tool("local__run_cmd"),
            """{"command":"dotnet build","workingDirectory":"C:\\Work\\App"}""",
            attempts);

        Assert.NotNull(violation);
    }

    [Fact]
    public void GetViolation_AllowsBuildAgainAfterSourceMutation()
    {
        var step = NewStep(PlanStepKind.Build);
        var attempts = new[]
        {
            Completed(
                "build-1",
                "local__run_cmd",
                """{"command":"dotnet build","workingDirectory":"C:\\Work\\App"}""",
                "Build succeeded."),
            Completed(
                "write-1",
                "local__write_text_file",
                """{"path":"C:\\Work\\App\\Program.cs","content":"Console.WriteLine(1);"}""",
                "Wrote file.")
        };

        var violation = SuccessfulToolCallLoopPolicy.GetViolation(
            step,
            Tool("local__run_cmd"),
            """{"command":"dotnet build","workingDirectory":"C:\\Work\\App"}""",
            attempts);

        Assert.Null(violation);
    }

    [Fact]
    public void GetViolation_RejectsRepeatedSuccessfulPackageAddition()
    {
        var step = NewStep(PlanStepKind.AddDependency);
        var attempts = new[]
        {
            Completed(
                "package-1",
                "local__run_cmd",
                """{"command":"dotnet add package Contoso.SensorSdk --version 1.2.3","workingDirectory":"C:\\Work\\App"}""",
                """{"exitCode":0,"stdOut":"PackageReference added."}""")
        };

        var violation = SuccessfulToolCallLoopPolicy.GetViolation(
            step,
            Tool("local__run_cmd"),
            """{"command":"dotnet add package Contoso.SensorSdk --version 1.2.3","workingDirectory":"C:\\Work\\App"}""",
            attempts);

        Assert.NotNull(violation);
    }

    [Fact]
    public void GetViolation_DoesNotTreatRuntimePollingAsDeterministicArtifactLoop()
    {
        var step = NewStep(PlanStepKind.RuntimeVerify);
        var attempts = new[]
        {
            Completed(
                "read-process-1",
                "local__read_managed_process",
                """{"processId":"process-1"}""",
                "No output yet.")
        };

        var violation = SuccessfulToolCallLoopPolicy.GetViolation(
            step,
            Tool("local__read_managed_process"),
            """{"processId":"process-1"}""",
            attempts);

        Assert.Null(violation);
    }

    private static PlanStep NewStep(PlanStepKind kind)
        => new(
            "step-1",
            "plan-1",
            1,
            kind.ToString(),
            "Complete the current step.",
            "[\"Objective evidence exists\"]",
            PlanStepStatus.Running,
            StepKind: kind);

    private static ToolAttemptSummary Completed(
        string id,
        string toolName,
        string arguments,
        string result)
        => new(id, "step-1", toolName, arguments, "Completed", null, "Accepted", result);

    private static McpToolDescriptor Tool(string stableName)
        => new("local", stableName, stableName, stableName, "{}", false, true);
}
