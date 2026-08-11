using LlamaAgent.Application.Planning;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Steps;

public interface IStepInstructionCatalog
{
    string BuildInstruction(PlanStep step);
}

public sealed class StepInstructionCatalog : IStepInstructionCatalog
{
    public string BuildInstruction(PlanStep step)
        => new PlanStepKindClassifier().Classify(step) switch
        {
            PlanStepKind.ScaffoldProject =>
                "STEP KIND: ScaffoldProject. Produce objective scaffold evidence only; do not perform unrelated research or implementation beyond the scaffold.",
            PlanStepKind.AddDependency =>
                "STEP KIND: AddDependency. Add/restore the dependency and cite package/project evidence. Do not turn this into generic research unless package identity is unknown.",
            PlanStepKind.WebResearch =>
                "STEP KIND: WebResearch. Use the selected dedicated web research/search tool immediately. One sufficient result is enough: extract the requested current value, units/currency, source context and timestamp or market status, then complete the step with that persisted evidence. Do not inspect local projects/processes, invent unavailable finance tools, or repeat an identical query.",
            PlanStepKind.DependencyResearch =>
                "STEP KIND: DependencyResearch. Use objective package/docs/search evidence before claiming completion.",
            PlanStepKind.ApiGrounding =>
                "STEP KIND: ApiGrounding. Verify public types, members, signatures, documentation, or a minimal compile probe before implementation edits.",
            PlanStepKind.Implement =>
                "STEP KIND: Implement. Modify the target source artifacts and cite write/read evidence; build verification belongs in a Build step unless this step explicitly includes it.",
            PlanStepKind.Build =>
                "STEP KIND: Build. Produce successful build evidence or a concrete compiler failure for recovery; do not recreate the project after a successful build. For STM32/CubeIDE or other embedded projects, prefer the specialized embedded build tool, which resolves bundled make/compiler paths; do not assume that a global make executable exists in PATH.",
            PlanStepKind.RuntimeVerify =>
                "STEP KIND: RuntimeVerify. Use managed/non-blocking process workflow for interactive, continuous, service, or UI processes.",
            PlanStepKind.ArtifactInspect =>
                "STEP KIND: ArtifactInspect. Inspect persisted artifacts and cite objective evidence. When the step gives an exact file path, read that file directly; do not run entry-point, build-system, package, web, or assembly discovery first. After the requested declarations or integration points are present in persisted read/search evidence, complete the step instead of rereading unchanged files.",
            PlanStepKind.Cleanup =>
                "STEP KIND: Cleanup. Remove or move only the artifacts required to restore the canonical workspace state, then inspect the result.",
            PlanStepKind.FinalReport =>
                "STEP KIND: FinalReport. Summarize only persisted evidence and unresolved issues; do not invent success.",
            _ =>
                "STEP KIND: Generic. Use the smallest objective tool sequence that advances this step and cite persisted evidence."
        };
}
