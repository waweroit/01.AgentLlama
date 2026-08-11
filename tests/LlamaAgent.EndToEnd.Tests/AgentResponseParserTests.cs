using System.IO;
using LlamaAgent.Application.Agent;
using LlamaAgent.Core.Agent;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class AgentResponseParserTests
{
    [Fact]
    public void ExtractJson_ReadsFencedJsonObject()
    {
        var json = AgentResponseParser.ExtractJson("""
            ```json
            {"decision":"continue","message":"ok"}
            ```
            """);

        Assert.Equal("""{"decision":"continue","message":"ok"}""", json);
    }

    [Fact]
    public void ParseDecision_NormalizesMemoryValuesAndCapsTags()
    {
        var decision = AgentResponseParser.ParseDecision("""
            {
              "decision": "complete-step",
              "message": "Step is done.",
              "stepResult": {
                "summary": "Created and verified.",
                "successCriteriaMet": true,
                "evidenceRefs": ["tool-1", "tool-1", "artifact-1"]
              },
              "memoryCandidates": [
                {
                  "scope": "workspace",
                  "category": "failurepattern",
                  "memoryKey": "cpu-package-search",
                  "content": "Package research must cite MCP web evidence.",
                  "tags": ["cpu", "temperature", "temperature", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"],
                  "importance": 200,
                  "confidence": 1.5
                }
              ]
            }
            """);

        Assert.Equal(AgentControlDecision.CompleteStep, decision.Decision);
        Assert.NotNull(decision.StepResult);
        Assert.True(decision.StepResult.SuccessCriteriaMet);
        Assert.Equal(["tool-1", "artifact-1"], decision.StepResult.EvidenceRefs);

        var memory = Assert.Single(decision.MemoryCandidates);
        Assert.Equal("Workspace", memory.Scope);
        Assert.Equal("FailurePattern", memory.Category);
        Assert.Equal(100, memory.Importance);
        Assert.Equal(1, memory.Confidence);
        Assert.Equal(3, memory.Tags.Count);
        Assert.All(memory.Tags, tag => Assert.True(tag.Length <= 80));
    }

    [Fact]
    public void ParseFinalGoalAudit_RejectsSuccessfulAuditWithFailedToolEvidence()
    {
        var snapshot = new RollingProgressSnapshot(
            "task-1",
            "Create CPU temperature reader.",
            @"C:\Temp\CpuTemperatureReader",
            1,
            2,
            [
                new RollingProgressStep(
                    1,
                    1,
                    1,
                    "Build",
                    "Build the app.",
                    "Completed",
                    "Build failed.",
                    ["tool-1"],
                    null)
            ],
            [
                new RollingToolOutcome(
                    "tool-1",
                    "step-1",
                    "local__run_cmd",
                    "Failed",
                    false,
                    false,
                    "dotnet build failed",
                    "Compilation failed.",
                    EvidenceTrustLevel.Observed)
            ],
            [],
            null,
            DateTimeOffset.UtcNow);

        var ex = Assert.Throws<InvalidDataException>(() => AgentResponseParser.ParseFinalGoalAudit("""
            {
              "goalSatisfied": true,
              "summary": "The task is done.",
              "openIssues": [],
              "evidenceRefs": ["tool-1"],
              "requirements": [{"id": "build", "status": "passed"}]
            }
            """, snapshot));

        Assert.Contains("failed or unresolved tool evidence", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
