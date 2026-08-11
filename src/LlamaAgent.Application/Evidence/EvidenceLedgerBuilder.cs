using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Evidence;

public interface IEvidenceLedgerBuilder
{
    EvidenceLedger Build(
        IReadOnlyList<RollingToolOutcome> outcomes,
        IReadOnlyList<PlanStep> steps,
        IReadOnlyList<TaskArtifact> artifacts,
        IReadOnlyList<string> knownEvidenceIds);
}

public sealed class EvidenceLedgerBuilder(IEvidencePolicy? evidencePolicy = null) : IEvidenceLedgerBuilder
{
    private readonly IEvidencePolicy _evidencePolicy = evidencePolicy ?? new EvidencePolicy();

    public EvidenceLedger Build(
        IReadOnlyList<RollingToolOutcome> outcomes,
        IReadOnlyList<PlanStep> steps,
        IReadOnlyList<TaskArtifact> artifacts,
        IReadOnlyList<string> knownEvidenceIds)
    {
        var completedOutcomes = outcomes
            .Where(outcome => string.Equals(outcome.Status, "Completed", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var failedOutcomes = outcomes
            .Where(outcome => !string.Equals(outcome.Status, "Completed", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        return new EvidenceLedger(
            LatestSuccessfulBuild: completedOutcomes.LastOrDefault(IsBuildOutcome) is { } build
                ? ToEvidenceItem(build, "LatestSuccessfulBuild")
                : null,
            LatestBuildFailure: failedOutcomes.LastOrDefault(IsBuildOutcome) is { } buildFailure
                ? ToEvidenceItem(buildFailure, "LatestBuildFailure")
                : null,
            CurrentSourceRevision: BuildSourceRevision(artifacts),
            LatestRuntimeObservation: completedOutcomes.LastOrDefault(IsRuntimeOutcome) is { } runtime
                ? ToEvidenceItem(runtime, "LatestRuntimeObservation")
                : null,
            LatestRuntimeFailure: failedOutcomes.LastOrDefault(IsRuntimeOutcome) is { } runtimeFailure
                ? ToEvidenceItem(runtimeFailure, "LatestRuntimeFailure")
                : null,
            VerifiedApiFacts: BuildApiFacts(artifacts),
            PackageResearchFindings: BuildPackageResearchFindings(outcomes, artifacts),
            RequirementViolations: BuildRequirementViolations(outcomes),
            RejectedArtifacts: BuildRejectedArtifacts(outcomes, artifacts),
            RejectedStrategies: BuildRejectedStrategies(failedOutcomes),
            OpenIssues: BuildOpenIssues(steps, failedOutcomes),
            KnownEvidenceIds: knownEvidenceIds
                .Concat(outcomes.TakeLast(24).Select(outcome => outcome.Id))
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .Take(40)
                .ToArray());
    }

    private EvidenceItem ToEvidenceItem(RollingToolOutcome outcome, string kind)
        => new(
            outcome.Id,
            kind,
            Truncate(outcome.ResultSummary ?? outcome.Error ?? outcome.ToolName, 600),
            _evidencePolicy.Classify(outcome),
            outcome.StepId,
            outcome.ToolName);

    private static EvidenceItem? BuildSourceRevision(IReadOnlyList<TaskArtifact> artifacts)
    {
        var source = artifacts.LastOrDefault(artifact =>
            string.Equals(artifact.ArtifactType, "SourceFile", StringComparison.OrdinalIgnoreCase)
            || string.Equals(artifact.ArtifactType, "DotNetProject", StringComparison.OrdinalIgnoreCase));
        return source is null
            ? null
            : new EvidenceItem(
                source.Id,
                "CurrentSourceRevision",
                $"{source.ArtifactType}: {source.CanonicalPath}",
                EvidenceTrustLevel.Observed,
                ObservedAt: source.UpdatedAt);
    }

    private static IReadOnlyList<DependencyApiFacts> BuildApiFacts(IReadOnlyList<TaskArtifact> artifacts)
        => artifacts
            .Where(artifact => string.Equals(artifact.ArtifactType, "ApiFacts", StringComparison.OrdinalIgnoreCase))
            .GroupBy(
                artifact => (ReadMetadataString(artifact.MetadataJson, "packageId") ?? "unknown")
                            + "|" + (ReadMetadataString(artifact.MetadataJson, "packageVersion") ?? "unknown")
                            + "|" + (ReadMetadataString(artifact.MetadataJson, "assemblySha256")
                                      ?? ReadMetadataString(artifact.MetadataJson, "sha256")
                                      ?? artifact.CanonicalPath),
                StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(artifact => artifact.UpdatedAt).First())
            .OrderByDescending(artifact => artifact.UpdatedAt)
            .Select(artifact => new DependencyApiFacts(
                ReadMetadataString(artifact.MetadataJson, "packageId") ?? "unknown",
                ReadMetadataString(artifact.MetadataJson, "packageVersion") ?? "unknown",
                ReadMetadataArray(artifact.MetadataJson, "verifiedTypes")
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(16)
                    .ToArray(),
                ReadMetadataArray(artifact.MetadataJson, "verifiedMembers")
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(24)
                    .ToArray(),
                ReadMetadataArray(artifact.MetadataJson, "evidenceRefs")
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .Distinct(StringComparer.Ordinal)
                    .TakeLast(4)
                    .ToArray()))
            .Take(3)
            .ToArray();

    private static IReadOnlyList<PackageResearchFinding> BuildPackageResearchFindings(
        IReadOnlyList<RollingToolOutcome> outcomes,
        IReadOnlyList<TaskArtifact> artifacts)
    {
        var fromArtifacts = artifacts
            .Where(artifact => string.Equals(artifact.ArtifactType, "PackageReference", StringComparison.OrdinalIgnoreCase))
            .Select(artifact => new PackageResearchFinding(
                ReadMetadataString(artifact.MetadataJson, "packageId") ?? artifact.CanonicalPath,
                ReadMetadataString(artifact.MetadataJson, "packageVersion"),
                "Package reference recorded in ArtifactRegistry.",
                ReadMetadataArray(artifact.MetadataJson, "evidenceRefs")));
        var fromOutcomes = outcomes
            .Where(outcome => string.Equals(outcome.Status, "Completed", StringComparison.OrdinalIgnoreCase)
                              && ContainsAny(outcome.ToolName + " " + outcome.ResultSummary, "nuget", "package", "open_url", "web", "http"))
            .Select(outcome => new PackageResearchFinding(
                "unknown",
                null,
                Truncate(outcome.ResultSummary ?? outcome.ToolName, 500),
                [outcome.Id]));
        return fromArtifacts
            .Concat(fromOutcomes)
            .DistinctBy(finding => finding.PackageId + ":" + finding.PackageVersion, StringComparer.OrdinalIgnoreCase)
            .TakeLast(6)
            .ToArray();
    }

    private static IReadOnlyList<RequirementViolation> BuildRequirementViolations(IReadOnlyList<RollingToolOutcome> outcomes)
        => outcomes
            .Where(outcome => string.Equals(outcome.ArtifactValidation, "Rejected", StringComparison.OrdinalIgnoreCase))
            .Select(outcome => new RequirementViolation(
                "artifact-validation",
                Truncate(outcome.ResultSummary ?? outcome.Error ?? "Artifact validation rejected evidence.", 500),
                outcome.Id))
            .TakeLast(8)
            .ToArray();

    private static IReadOnlyList<RejectedArtifact> BuildRejectedArtifacts(
        IReadOnlyList<RollingToolOutcome> outcomes,
        IReadOnlyList<TaskArtifact> artifacts)
    {
        var rejectedOutcomes = outcomes
            .Where(outcome => string.Equals(outcome.ArtifactValidation, "Rejected", StringComparison.OrdinalIgnoreCase))
            .Select(outcome => new RejectedArtifact(
                "ToolArtifact",
                outcome.ToolName,
                Truncate(outcome.ResultSummary ?? outcome.Error ?? "Rejected by artifact validation.", 500),
                outcome.Id));
        var rejectedArtifacts = artifacts
            .Where(artifact => !artifact.IsCurrent)
            .Select(artifact => new RejectedArtifact(
                artifact.ArtifactType,
                artifact.CanonicalPath,
                "Artifact is no longer current.",
                artifact.Id));
        return rejectedOutcomes.Concat(rejectedArtifacts).TakeLast(8).ToArray();
    }

    private static IReadOnlyList<string> BuildOpenIssues(
        IReadOnlyList<PlanStep> steps,
        IReadOnlyList<RollingToolOutcome> failedOutcomes)
    {
        var activePlanId = steps.LastOrDefault()?.PlanId;
        var activeSteps = activePlanId is null
            ? Array.Empty<PlanStep>()
            : steps.Where(step => string.Equals(step.PlanId, activePlanId, StringComparison.Ordinal)).ToArray();
        var activeIncompleteStepIds = activeSteps
            .Where(step => step.Status != PlanStepStatus.Completed)
            .Select(step => step.Id)
            .ToHashSet(StringComparer.Ordinal);

        var unresolvedStepIssues = activeSteps
            .Where(step => step.Status is PlanStepStatus.Blocked or PlanStepStatus.Failed)
            .Select(step => step.LastError ?? $"{step.Title} is {step.Status}.");
        var unresolvedToolIssues = failedOutcomes
            .Where(outcome => IsUnresolvedToolOutcome(outcome, activeIncompleteStepIds))
            .Select(outcome => outcome.Error ?? $"{outcome.ToolName} ended as {outcome.Status}.");

        return unresolvedStepIssues
            .Concat(unresolvedToolIssues)
            .Where(issue => !string.IsNullOrWhiteSpace(issue))
            .Select(issue => Truncate(issue, 500))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .TakeLast(8)
            .ToArray();
    }

    private static bool IsUnresolvedToolOutcome(
        RollingToolOutcome outcome,
        IReadOnlySet<string> activeIncompleteStepIds)
    {
        if (ContainsAny(outcome.Status, "Pending", "Dispatched", "UnknownAfterRestart"))
        {
            return true;
        }

        return string.Equals(outcome.Status, "Failed", StringComparison.OrdinalIgnoreCase)
               && (outcome.StepId is null || activeIncompleteStepIds.Contains(outcome.StepId));
    }

    private static IReadOnlyList<RejectedStrategy> BuildRejectedStrategies(IReadOnlyList<RollingToolOutcome> failedOutcomes)
        => failedOutcomes
            .Where(outcome => !string.IsNullOrWhiteSpace(outcome.Error) || !string.IsNullOrWhiteSpace(outcome.ResultSummary))
            .GroupBy(outcome => BuildFailureCluster(outcome), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() >= 2)
            .Select(group => new RejectedStrategy(
                group.Key,
                "Repeated failed runtime/tool outcome cluster: " + Truncate(group.Last().Error ?? group.Last().ResultSummary ?? group.Last().ToolName, 400),
                group.Select(outcome => outcome.Id).Distinct(StringComparer.Ordinal).TakeLast(5).ToArray()))
            .TakeLast(8)
            .ToArray();

    private static string BuildFailureCluster(RollingToolOutcome outcome)
    {
        var text = outcome.ToolName + " " + outcome.Error + " " + outcome.ResultSummary;
        var compilerCodes = System.Text.RegularExpressions.Regex.Matches(
                text,
                @"CS\d{4}",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)
            .Select(match => match.Value.ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .Take(8)
            .ToArray();
        return compilerCodes.Length > 0
            ? outcome.ToolName + ":" + string.Join(",", compilerCodes)
            : outcome.ToolName + ":" + Truncate(text.ToLowerInvariant(), 160);
    }

    private static bool IsBuildOutcome(RollingToolOutcome outcome)
        => ContainsAny(outcome.ToolName + " " + outcome.ResultSummary, "dotnet_build", "dotnet build", "build");

    private static bool IsRuntimeOutcome(RollingToolOutcome outcome)
        => ContainsAny(outcome.ToolName + " " + outcome.ResultSummary, "managed_process", "start_process", "run_dot_net_project", "runtime", "process");

    private static IReadOnlyList<string> ReadMetadataArray(string json, string propertyName)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty(propertyName, out var node)
                   && node.ValueKind == System.Text.Json.JsonValueKind.Array
                ? node.EnumerateArray()
                    .Where(item => item.ValueKind == System.Text.Json.JsonValueKind.String)
                    .Select(item => item.GetString() ?? string.Empty)
                    .Where(item => item.Length > 0)
                    .Take(100)
                    .ToArray()
                : [];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private static string? ReadMetadataString(string json, string propertyName)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty(propertyName, out var node)
                   && node.ValueKind == System.Text.Json.JsonValueKind.String
                ? node.GetString()
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static bool ContainsAny(string? value, params string[] fragments)
        => fragments.Any(fragment => value?.Contains(fragment, StringComparison.OrdinalIgnoreCase) == true);

    private static string Truncate(string value, int maximumLength)
        => value.Length <= maximumLength ? value : value[..maximumLength];
}
