using System.Text.Json;
using LlamaAgent.Application.Requirements;
using LlamaAgent.Core.Agent;
using LlamaAgent.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class RequirementContractTests
{
    [Fact]
    public void Extractor_CreatesDurableConstraintShape_FromExplicitTaskText()
    {
        var contract = new TaskRequirementExtractor().Extract(
            "Do not use Random or simulated data. The value must be greater than 0.");

        Assert.Contains(contract.ForbiddenMechanisms, item => item.Id == "forbidden-random");
        Assert.Contains(contract.ForbiddenMechanisms, item => item.Id == "forbidden-simulated-values");
        Assert.Contains(contract.RuntimeAssertions, item => item.Id == "runtime-positive-value");
    }

    [Fact]
    public void Extractor_DoesNotBakeSemanticCpuSensorMechanismsIntoHardForbiddenPatterns()
    {
        var contract = new TaskRequirementExtractor().Extract(
            "Do not use WMI or ACPI Thermal Zone as the primary CPU temperature reading mechanism.");

        Assert.DoesNotContain(
            contract.ForbiddenMechanisms,
            item => item.Id.Contains("wmi", StringComparison.OrdinalIgnoreCase)
                    || item.Id.Contains("acpi", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(contract.RequiredBehaviors, item => item.Id == "respect-forbidden-mechanisms");
    }

    [Fact]
    public void Extractor_CapturesDeepestRequiredProjectDirectory()
    {
        var contract = new TaskRequirementExtractor().Extract(
            "Create a C# .NET program in C:\\Temp. The project must be located in directory: C:\\Temp\\CpuTemperatureReader.");

        var artifact = Assert.Single(contract.RequiredArtifacts);
        Assert.Equal("artifact-project-directory", artifact.Id);
        Assert.Equal("C:\\Temp\\CpuTemperatureReader", artifact.PathHint);
    }

    [Fact]
    public void Extractor_TrimsNaturalLanguageAfterRequiredProjectDirectory()
    {
        var contract = new TaskRequirementExtractor().Extract(
            "Create a .NET project in C:\\Temp\\CpuTemperatureReader that real-time reads and displays CPU temperature every second.");

        var artifact = Assert.Single(contract.RequiredArtifacts);
        Assert.Equal("artifact-project-directory", artifact.Id);
        Assert.Equal("C:\\Temp\\CpuTemperatureReader", artifact.PathHint);
    }

    [Fact]
    public void Extractor_TrimsPurposeClauseAfterUnquotedDirectoryWithSpaces()
    {
        var contract = new TaskRequirementExtractor().Extract(
            "Create files in C:\\Users\\wawer\\Desktop\\GIT_Projects\\STM32_Projects\\STM32_16.NRF24L01 _F411 for the NRF24L01 module under FreeRTOS.");

        var artifact = Assert.Single(contract.RequiredArtifacts);
        Assert.Equal("artifact-project-directory", artifact.Id);
        Assert.Equal(
            "C:\\Users\\wawer\\Desktop\\GIT_Projects\\STM32_Projects\\STM32_16.NRF24L01 _F411",
            artifact.PathHint);
    }

    [Fact]
    public async Task ConstraintValidator_RejectsChangedArtifact_ThatUsesForbiddenMechanism()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.Requirements", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "Program.cs");
        await File.WriteAllTextAsync(file, "var random = new Random();");
        try
        {
            var contract = new TaskRequirementExtractor().Extract("Do not use Random.");
            var result = await new RequirementConstraintValidator().ValidateChangedArtifactAsync(
                contract,
                new ToolExecutionResult(
                    "local__write_text_file",
                    JsonSerializer.Serialize(new { filePath = file }, AgentJson.Options),
                    "written",
                    IsError: false,
                    EvidenceRef: "tool-1"),
                CancellationToken.None);

            Assert.False(result.Accepted);
            Assert.Contains(result.Violations, violation => violation.RequirementId == "forbidden-random");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ConstraintValidator_DoesNotRejectToolLogsThatMentionForbiddenPattern()
    {
        var contract = new TaskRequirementContract(
            RequiredArtifacts: [],
            RequiredBehaviors: [new BehaviorRequirement("respect-forbidden-mechanisms", "Respect explicit prohibitions from the original goal.")],
            ForbiddenMechanisms:
            [
                new ForbiddenMechanism(
                    "forbidden-wmi-primary",
                    "Do not use WMI as the primary read mechanism.",
                    ["System.Management"])
            ],
            RuntimeAssertions: [],
            RequiredEvidence: [],
            RequiredFinalReportFields: []);

        var result = await new RequirementConstraintValidator().ValidateChangedArtifactAsync(
            contract,
            new ToolExecutionResult(
                "local__run_cmd",
                JsonSerializer.Serialize(new
                {
                    command = "dotnet add package OpenHardwareMonitorLibCore --version 1.0.2",
                    workingDirectory = @"C:\Temp\CpuTemperatureReader"
                }, AgentJson.Options),
                "Restored package. Dependency System.Management was downloaded as a transitive package.",
                IsError: false,
                EvidenceRef: "tool-restore"),
            CancellationToken.None);

        Assert.True(result.Accepted);
    }

    [Fact]
    public async Task ConstraintValidator_RejectsNestedDotNetProject_WhenProjectDirectoryIsRequired()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.Requirements", Guid.NewGuid().ToString("N"));
        var expectedDirectory = Path.Combine(root, "CpuTemperatureReader");
        var nestedDirectory = Path.Combine(expectedDirectory, "CpuTemperatureReader");
        Directory.CreateDirectory(nestedDirectory);
        await File.WriteAllTextAsync(Path.Combine(nestedDirectory, "CpuTemperatureReader.csproj"), "<Project />");
        try
        {
            var contract = new TaskRequirementContract(
                RequiredArtifacts:
                [
                    new RequiredArtifact(
                        "artifact-project-directory",
                        $"Project file must be created directly in {expectedDirectory}.",
                        expectedDirectory)
                ],
                RequiredBehaviors: [],
                ForbiddenMechanisms: [],
                RuntimeAssertions: [],
                RequiredEvidence: [],
                RequiredFinalReportFields: []);

            var result = await new RequirementConstraintValidator().ValidateChangedArtifactAsync(
                contract,
                new ToolExecutionResult(
                    "local__create_dot_net_project",
                    JsonSerializer.Serialize(new { directory = expectedDirectory, name = "CpuTemperatureReader" }, AgentJson.Options),
                    $"Project created at {Path.Combine(nestedDirectory, "CpuTemperatureReader.csproj")}",
                    IsError: false,
                    EvidenceRef: "tool-1"),
                CancellationToken.None);

            Assert.False(result.Accepted);
            Assert.Contains(result.Violations, violation => violation.RequirementId == "artifact-project-directory");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ConstraintValidator_AcceptsDirectDotNetProject_WhenProjectDirectoryIsRequired()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.Requirements", Guid.NewGuid().ToString("N"));
        var expectedDirectory = Path.Combine(root, "CpuTemperatureReader");
        Directory.CreateDirectory(expectedDirectory);
        await File.WriteAllTextAsync(Path.Combine(expectedDirectory, "CpuTemperatureReader.csproj"), "<Project />");
        try
        {
            var contract = new TaskRequirementContract(
                RequiredArtifacts:
                [
                    new RequiredArtifact(
                        "artifact-project-directory",
                        $"Project file must be created directly in {expectedDirectory}.",
                        expectedDirectory)
                ],
                RequiredBehaviors: [],
                ForbiddenMechanisms: [],
                RuntimeAssertions: [],
                RequiredEvidence: [],
                RequiredFinalReportFields: []);

            var result = await new RequirementConstraintValidator().ValidateChangedArtifactAsync(
                contract,
                new ToolExecutionResult(
                    "local__create_dot_net_project",
                    JsonSerializer.Serialize(new { directory = expectedDirectory, name = "CpuTemperatureReader" }, AgentJson.Options),
                    $"Project created at {Path.Combine(expectedDirectory, "CpuTemperatureReader.csproj")}",
                    IsError: false,
                    EvidenceRef: "tool-1"),
                CancellationToken.None);

            Assert.True(result.Accepted);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ConstraintValidator_RejectsDirectDotNetProject_WhenSameNameNestedProjectAlsoExists()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.Requirements", Guid.NewGuid().ToString("N"));
        var expectedDirectory = Path.Combine(root, "CpuTemperatureReader");
        var nestedDirectory = Path.Combine(expectedDirectory, "CpuTemperatureReader");
        Directory.CreateDirectory(nestedDirectory);
        await File.WriteAllTextAsync(Path.Combine(expectedDirectory, "CpuTemperatureReader.csproj"), "<Project />");
        await File.WriteAllTextAsync(Path.Combine(nestedDirectory, "CpuTemperatureReader.csproj"), "<Project />");
        try
        {
            var contract = new TaskRequirementContract(
                RequiredArtifacts:
                [
                    new RequiredArtifact(
                        "artifact-project-directory",
                        $"Project file must be created directly in {expectedDirectory}.",
                        expectedDirectory)
                ],
                RequiredBehaviors: [],
                ForbiddenMechanisms: [],
                RuntimeAssertions: [],
                RequiredEvidence: [],
                RequiredFinalReportFields: []);

            var result = await new RequirementConstraintValidator().ValidateChangedArtifactAsync(
                contract,
                new ToolExecutionResult(
                    "local__create_dot_net_project",
                    JsonSerializer.Serialize(new { directory = expectedDirectory, name = "CpuTemperatureReader" }, AgentJson.Options),
                    $"Project created at {Path.Combine(expectedDirectory, "CpuTemperatureReader.csproj")}",
                    IsError: false,
                    EvidenceRef: "tool-1"),
                CancellationToken.None);

            Assert.False(result.Accepted);
            Assert.Contains(result.Violations, violation => violation.Description.Contains("nested project", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ConstraintValidator_RejectsDotNetProjectCreatedOutsideRequiredDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.Requirements", Guid.NewGuid().ToString("N"));
        var expectedDirectory = Path.Combine(root, "CpuTemperatureReader");
        var wrongDirectory = Path.Combine(root, "CpuTemperatureReaderTemp");
        Directory.CreateDirectory(wrongDirectory);
        await File.WriteAllTextAsync(Path.Combine(wrongDirectory, "CpuTemperatureReader.csproj"), "<Project />");
        try
        {
            var contract = new TaskRequirementContract(
                RequiredArtifacts:
                [
                    new RequiredArtifact(
                        "artifact-project-directory",
                        $"Project file must be created directly in {expectedDirectory}.",
                        expectedDirectory)
                ],
                RequiredBehaviors: [],
                ForbiddenMechanisms: [],
                RuntimeAssertions: [],
                RequiredEvidence: [],
                RequiredFinalReportFields: []);

            var result = await new RequirementConstraintValidator().ValidateChangedArtifactAsync(
                contract,
                new ToolExecutionResult(
                    "local__create_dot_net_project",
                    JsonSerializer.Serialize(new { directory = wrongDirectory, name = "CpuTemperatureReader" }, AgentJson.Options),
                    $"Project created at {Path.Combine(wrongDirectory, "CpuTemperatureReader.csproj")}",
                    IsError: false,
                    EvidenceRef: "tool-1"),
                CancellationToken.None);

            Assert.False(result.Accepted);
            Assert.Contains(result.Violations, violation => violation.Description.Contains(wrongDirectory, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SqliteStore_PersistsLatestRequirementContract_ForTaskRun()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.RequirementStore", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);
        try
        {
            await new SqliteDatabaseInitializer(databasePath, Path.Combine(root, "backups"), enableWal: true)
                .InitializeAsync(CancellationToken.None);
            var store = new SqliteAgentStateStore(databasePath);
            var state = await store.CreateTaskWithPlanAsync(
                "Requirements",
                "Do not use Random.",
                workspace,
                new PlanDraft("Do not use Random.", [new PlanStepDraft("Implement", "Implement safely", ["No Random"])]),
                "{}",
                CancellationToken.None);
            var contract = new TaskRequirementExtractor().Extract(state.Task.OriginalGoal);

            await store.SaveTaskRequirementContractAsync(state.Task.Id, contract, CancellationToken.None);
            var loaded = await store.LoadLatestTaskRequirementContractAsync(state.Task.Id, CancellationToken.None);

            Assert.NotNull(loaded);
            Assert.Contains(loaded.ForbiddenMechanisms, item => item.Id == "forbidden-random");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
