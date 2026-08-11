using LlamaAgent.Application.Steps;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class DeterministicStepCompletionPolicyTests
{
    [Fact]
    public void Evaluate_CompletesAddDependencyAfterAcquisitionAndProjectVerification()
    {
        var step = NewStep(
            PlanStepKind.AddDependency,
            "Add Contoso.SensorSdk package",
            "Add the selected NuGet dependency to the project.",
            "[\"PackageReference exists in the project\"]");
        var attempts = new[]
        {
            Completed(
                "package-add",
                "local__run_cmd",
                """{"command":"dotnet add package Contoso.SensorSdk --version 1.2.3","workingDirectory":"C:\\Work\\App"}""",
                """{"exitCode":0,"stdOut":"Adding PackageReference for package 'Contoso.SensorSdk'."}"""),
            Completed(
                "project-inspect",
                "local__inspect_dot_net_project",
                """{"projectPath":"C:\\Work\\App\\App.csproj"}""",
                """{"path":"C:\\Work\\App\\App.csproj","packages":[{"id":"Contoso.SensorSdk","version":"1.2.3"}]}""")
        };

        var completion = DeterministicStepCompletionPolicy.Evaluate(step, attempts);

        Assert.NotNull(completion);
        Assert.Equal(["package-add", "project-inspect"], completion.EvidenceIds);
        Assert.Contains("Contoso.SensorSdk", completion.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Evaluate_DoesNotCompleteFromPackageCommandWithoutVerification()
    {
        var step = NewStep(
            PlanStepKind.AddDependency,
            "Add package",
            "Add the selected dependency.",
            "[\"PackageReference exists\"]");
        var attempts = new[]
        {
            Completed(
                "package-add",
                "local__run_cmd",
                """{"command":"dotnet add package Contoso.SensorSdk","workingDirectory":"C:\\Work\\App"}""",
                """{"exitCode":0}""")
        };

        Assert.Null(DeterministicStepCompletionPolicy.Evaluate(step, attempts));
    }

    [Fact]
    public void Evaluate_DoesNotCompleteMixedDependencyAndImplementationStep()
    {
        var step = NewStep(
            PlanStepKind.AddDependency,
            "Add package and implement code",
            "Add the dependency and implement code that uses it.",
            "[\"Package is added\",\"Implementation is written\"]");
        var attempts = new[]
        {
            Completed(
                "package-add",
                "local__run_cmd",
                """{"command":"dotnet add package Contoso.SensorSdk","workingDirectory":"C:\\Work\\App"}""",
                """{"exitCode":0}"""),
            Completed(
                "project-inspect",
                "local__inspect_dot_net_project",
                """{"projectPath":"C:\\Work\\App\\App.csproj"}""",
                """{"packages":[{"id":"Contoso.SensorSdk"}]}""")
        };

        Assert.Null(DeterministicStepCompletionPolicy.Evaluate(step, attempts));
    }

    [Fact]
    public void Evaluate_CompletesScaffoldFromSuccessfulProjectCreation()
    {
        var step = NewStep(
            PlanStepKind.ScaffoldProject,
            "Create console project",
            "Create the .NET console project in the canonical directory.",
            "[\"Project file exists\",\"TargetFramework is net10.0\"]");
        var attempts = new[]
        {
            Completed(
                "create-project",
                "local__create_dot_net_project",
                """{"directory":"C:\\Work\\App","framework":"net10.0"}""",
                """{"projectFiles":["C:\\Work\\App\\App.csproj"],"targetFramework":"net10.0","message":"Project created successfully; restore succeeded."}""")
        };

        var completion = DeterministicStepCompletionPolicy.Evaluate(step, attempts);

        Assert.NotNull(completion);
        Assert.Equal(["create-project"], completion.EvidenceIds);
    }

    [Fact]
    public void Evaluate_CompletesScaffoldFromLaterInspectionWithoutCitingFailedCreation()
    {
        var step = NewStep(
            PlanStepKind.ScaffoldProject,
            "Create console project",
            "Create or verify the .NET console project in the canonical directory.",
            "[\"Project file exists\",\"TargetFramework is net10.0\"]");
        var attempts = new[]
        {
            new ToolAttemptSummary(
                "failed-create",
                "step-1",
                "local__create_dot_net_project",
                """{"directory":"C:\\Work\\App","framework":"net10.0"}""",
                "Failed",
                "The directory already contains project files.",
                "Accepted",
                "Creation command failed."),
            Completed(
                "inspect-existing",
                "local__inspect_dot_net_project",
                """{"projectPath":"C:\\Work\\App\\App.csproj"}""",
                """{"path":"C:\\Work\\App\\App.csproj","targetFrameworks":["net10.0"],"packages":[]}""")
        };

        var completion = DeterministicStepCompletionPolicy.Evaluate(step, attempts);

        Assert.NotNull(completion);
        Assert.Equal(["inspect-existing"], completion.EvidenceIds);
        Assert.DoesNotContain("failed-create", completion.EvidenceIds);
    }

    [Fact]
    public void Evaluate_NeverAutoCompletesImplementationStep()
    {
        var step = NewStep(
            PlanStepKind.Implement,
            "Implement sensor reader",
            "Write the implementation.",
            "[\"Source code is changed\"]");
        var attempts = new[]
        {
            Completed(
                "write-source",
                "local__write_text_file",
                """{"path":"C:\\Work\\App\\Program.cs","content":"code"}""",
                "Wrote source file.")
        };

        Assert.Null(DeterministicStepCompletionPolicy.Evaluate(step, attempts));
    }

    private static PlanStep NewStep(
        PlanStepKind kind,
        string title,
        string objective,
        string criteria)
        => new(
            "step-1",
            "plan-1",
            1,
            title,
            objective,
            criteria,
            PlanStepStatus.Running,
            StepKind: kind);

    private static ToolAttemptSummary Completed(
        string id,
        string toolName,
        string arguments,
        string result)
        => new(id, "step-1", toolName, arguments, "Completed", null, "Accepted", result);
}
