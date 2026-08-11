using System.Text.Json;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Evidence;

/// <summary>
/// Produces a step-specific, size-bounded view of the durable evidence ledger.
/// Full evidence remains in SQLite and can be retrieved again by evidence id.
/// </summary>
public sealed class EvidenceLedgerContextProjector
{
    public EvidenceLedger Project(
        EvidenceLedger source,
        PlanStep currentStep,
        int maximumTokenBudget)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(currentStep);

        var maximumCharacters = Math.Max(1024, maximumTokenBudget * 2);
        var queryTokens = Tokenize(
            currentStep.Title + " " + currentStep.Objective + " " + currentStep.SuccessCriteriaJson);
        var limits = ProjectionLimits.Default;

        for (var attempt = 0; attempt < 6; attempt++)
        {
            var candidate = CreateProjection(source, currentStep.StepKind, queryTokens, limits);
            if (JsonSerializer.Serialize(candidate, AgentJson.Options).Length <= maximumCharacters)
            {
                return candidate;
            }

            limits = limits.Reduce();
        }

        return CreateMinimalProjection(source, currentStep.StepKind);
    }

    private static EvidenceLedger CreateProjection(
        EvidenceLedger source,
        PlanStepKind stepKind,
        IReadOnlySet<string> queryTokens,
        ProjectionLimits limits)
    {
        var includePackages = stepKind is PlanStepKind.DependencyResearch
            or PlanStepKind.AddDependency
            or PlanStepKind.ApiGrounding
            or PlanStepKind.Implement
            or PlanStepKind.Generic
            or PlanStepKind.FinalReport;
        var includeApi = stepKind is PlanStepKind.DependencyResearch
            or PlanStepKind.ApiGrounding
            or PlanStepKind.Implement
            or PlanStepKind.Build
            or PlanStepKind.Generic
            or PlanStepKind.FinalReport;
        var includeBuild = stepKind is PlanStepKind.ApiGrounding
            or PlanStepKind.Implement
            or PlanStepKind.Build
            or PlanStepKind.RuntimeVerify
            or PlanStepKind.Generic
            or PlanStepKind.FinalReport;
        var includeRuntime = stepKind is PlanStepKind.RuntimeVerify
            or PlanStepKind.Generic
            or PlanStepKind.FinalReport;
        var includeRejectedArtifacts = stepKind is PlanStepKind.ArtifactInspect
            or PlanStepKind.Cleanup
            or PlanStepKind.Implement
            or PlanStepKind.Generic
            or PlanStepKind.FinalReport;
        var includeRejectedStrategies = stepKind is PlanStepKind.ApiGrounding
            or PlanStepKind.Implement
            or PlanStepKind.Build
            or PlanStepKind.Generic
            or PlanStepKind.FinalReport;

        return new EvidenceLedger(
            LatestSuccessfulBuild: includeBuild ? Compact(source.LatestSuccessfulBuild) : null,
            LatestBuildFailure: includeBuild ? Compact(source.LatestBuildFailure) : null,
            CurrentSourceRevision: Compact(source.CurrentSourceRevision),
            LatestRuntimeObservation: includeRuntime ? Compact(source.LatestRuntimeObservation) : null,
            LatestRuntimeFailure: includeRuntime ? Compact(source.LatestRuntimeFailure) : null,
            VerifiedApiFacts: includeApi
                ? ProjectApiFacts(source.VerifiedApiFacts, queryTokens, limits)
                : [],
            PackageResearchFindings: includePackages
                ? source.PackageResearchFindings
                    .TakeLast(limits.PackageFindings)
                    .Select(finding => finding with
                    {
                        Summary = Truncate(finding.Summary, limits.SummaryCharacters),
                        EvidenceRefs = finding.EvidenceRefs.TakeLast(limits.EvidenceRefsPerItem).ToArray()
                    })
                    .ToArray()
                : [],
            RequirementViolations: source.RequirementViolations
                .TakeLast(limits.RequirementViolations)
                .Select(violation => violation with
                {
                    Description = Truncate(violation.Description, limits.SummaryCharacters)
                })
                .ToArray(),
            RejectedArtifacts: includeRejectedArtifacts
                ? source.RejectedArtifacts
                    .TakeLast(limits.RejectedArtifacts)
                    .Select(artifact => artifact with
                    {
                        Reason = Truncate(artifact.Reason, limits.SummaryCharacters)
                    })
                    .ToArray()
                : [],
            RejectedStrategies: includeRejectedStrategies
                ? source.RejectedStrategies
                    .TakeLast(limits.RejectedStrategies)
                    .Select(strategy => strategy with
                    {
                        Fingerprint = Truncate(strategy.Fingerprint, 240),
                        Reason = Truncate(strategy.Reason, limits.SummaryCharacters),
                        EvidenceRefs = strategy.EvidenceRefs.TakeLast(limits.EvidenceRefsPerItem).ToArray()
                    })
                    .ToArray()
                : [],
            OpenIssues: source.OpenIssues
                .TakeLast(limits.OpenIssues)
                .Select(issue => Truncate(issue, limits.SummaryCharacters))
                .ToArray(),
            KnownEvidenceIds: source.KnownEvidenceIds
                .TakeLast(limits.KnownEvidenceIds)
                .ToArray());
    }

    private static IReadOnlyList<DependencyApiFacts> ProjectApiFacts(
        IReadOnlyList<DependencyApiFacts> facts,
        IReadOnlySet<string> queryTokens,
        ProjectionLimits limits)
        => facts
            .GroupBy(
                fact => fact.PackageId + "|" + fact.PackageVersion,
                StringComparer.OrdinalIgnoreCase)
            .Select(group => new DependencyApiFacts(
                group.Last().PackageId,
                group.Last().PackageVersion,
                RankAndTake(
                    group.SelectMany(fact => fact.VerifiedTypes),
                    queryTokens,
                    limits.TypesPerApiFact),
                RankAndTake(
                    group.SelectMany(fact => fact.VerifiedMembers),
                    queryTokens,
                    limits.MembersPerApiFact),
                group.SelectMany(fact => fact.EvidenceRefs)
                    .Distinct(StringComparer.Ordinal)
                    .TakeLast(limits.EvidenceRefsPerItem)
                    .ToArray()))
            .TakeLast(limits.ApiFacts)
            .ToArray();

    private static IReadOnlyList<string> RankAndTake(
        IEnumerable<string> values,
        IReadOnlySet<string> queryTokens,
        int maximumItems)
        => values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(value => new
            {
                Value = Truncate(value, 320),
                Score = queryTokens.Count(token => value.Contains(token, StringComparison.OrdinalIgnoreCase))
            })
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Value, StringComparer.OrdinalIgnoreCase)
            .Take(maximumItems)
            .Select(item => item.Value)
            .ToArray();

    private static EvidenceLedger CreateMinimalProjection(EvidenceLedger source, PlanStepKind stepKind)
    {
        var includeRuntime = stepKind is PlanStepKind.RuntimeVerify or PlanStepKind.FinalReport;
        return new EvidenceLedger(
            Compact(source.LatestSuccessfulBuild),
            Compact(source.LatestBuildFailure),
            Compact(source.CurrentSourceRevision),
            includeRuntime ? Compact(source.LatestRuntimeObservation) : null,
            includeRuntime ? Compact(source.LatestRuntimeFailure) : null,
            [],
            [],
            source.RequirementViolations.TakeLast(2).ToArray(),
            [],
            [],
            source.OpenIssues.TakeLast(2).Select(issue => Truncate(issue, 240)).ToArray(),
            source.KnownEvidenceIds.TakeLast(8).ToArray());
    }

    private static EvidenceItem? Compact(EvidenceItem? item)
        => item is null
            ? null
            : item with { Summary = Truncate(item.Summary, 480) };

    private static HashSet<string> Tokenize(string value)
        => value
            .Split([' ', '\t', '\r', '\n', '.', ',', ':', ';', '/', '\\', '-', '_', '(', ')', '[', ']'],
                StringSplitOptions.RemoveEmptyEntries)
            .Select(token => token.ToLowerInvariant())
            .Where(token => token.Length >= 3)
            .Distinct(StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);

    private static string Truncate(string value, int maximumLength)
        => value.Length <= maximumLength ? value : value[..maximumLength] + " [truncated]";

    private sealed record ProjectionLimits(
        int ApiFacts,
        int TypesPerApiFact,
        int MembersPerApiFact,
        int PackageFindings,
        int RequirementViolations,
        int RejectedArtifacts,
        int RejectedStrategies,
        int OpenIssues,
        int KnownEvidenceIds,
        int EvidenceRefsPerItem,
        int SummaryCharacters)
    {
        public static ProjectionLimits Default { get; } = new(
            ApiFacts: 4,
            TypesPerApiFact: 12,
            MembersPerApiFact: 24,
            PackageFindings: 4,
            RequirementViolations: 6,
            RejectedArtifacts: 6,
            RejectedStrategies: 6,
            OpenIssues: 8,
            KnownEvidenceIds: 30,
            EvidenceRefsPerItem: 6,
            SummaryCharacters: 480);

        public ProjectionLimits Reduce()
            => new(
                Math.Max(1, ApiFacts / 2),
                Math.Max(3, TypesPerApiFact / 2),
                Math.Max(5, MembersPerApiFact / 2),
                Math.Max(1, PackageFindings / 2),
                Math.Max(1, RequirementViolations / 2),
                Math.Max(1, RejectedArtifacts / 2),
                Math.Max(1, RejectedStrategies / 2),
                Math.Max(2, OpenIssues / 2),
                Math.Max(8, KnownEvidenceIds / 2),
                Math.Max(2, EvidenceRefsPerItem / 2),
                Math.Max(180, SummaryCharacters / 2));
    }
}
