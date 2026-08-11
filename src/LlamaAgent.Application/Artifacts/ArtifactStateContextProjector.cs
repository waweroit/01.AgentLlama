using System.Text.Json;
using LlamaAgent.Core.Agent;

namespace LlamaAgent.Application.Artifacts;

/// <summary>
/// Produces a compact executor-facing view of artifact state while retaining
/// complete artifact metadata in SQLite.
/// </summary>
public sealed class ArtifactStateContextProjector
{
    public DotNetProjectArtifactState Project(
        DotNetProjectArtifactState source,
        int maximumTokenBudget)
    {
        ArgumentNullException.ThrowIfNull(source);

        var maximumCharacters = Math.Max(1024, maximumTokenBudget * 2);
        var pathLimit = 20;
        var rejectedFactLimit = 16;
        var evidenceLimit = 24;

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var projected = CreateProjection(source, pathLimit, rejectedFactLimit, evidenceLimit);
            if (JsonSerializer.Serialize(projected, AgentJson.Options).Length <= maximumCharacters)
            {
                return projected;
            }

            pathLimit = Math.Max(4, pathLimit / 2);
            rejectedFactLimit = Math.Max(4, rejectedFactLimit / 2);
            evidenceLimit = Math.Max(6, evidenceLimit / 2);
        }

        return CreateProjection(source, 4, 4, 6);
    }

    private static DotNetProjectArtifactState CreateProjection(
        DotNetProjectArtifactState source,
        int pathLimit,
        int rejectedFactLimit,
        int evidenceLimit)
        => source with
        {
            PackageReferences = source.PackageReferences
                .GroupBy(package => package.PackageId, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.Last() with
                {
                    EvidenceRefs = group.SelectMany(item => item.EvidenceRefs)
                        .Distinct(StringComparer.Ordinal)
                        .TakeLast(4)
                        .ToArray()
                })
                .Take(20)
                .ToArray(),
            PackageApiMetadata = source.PackageApiMetadata
                .GroupBy(
                    package => package.PackageId + "|" + package.Version,
                    StringComparer.OrdinalIgnoreCase)
                .Select(group => group.Last() with
                {
                    EvidenceRefs = group.SelectMany(item => item.EvidenceRefs)
                        .Distinct(StringComparer.Ordinal)
                        .TakeLast(4)
                        .ToArray()
                })
                .Take(10)
                .ToArray(),
            ResolvedAssemblyPaths = source.ResolvedAssemblyPaths
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(pathLimit)
                .ToArray(),
            RejectedApiFacts = source.RejectedApiFacts
                .DistinctBy(fact => fact.Symbol, StringComparer.OrdinalIgnoreCase)
                .TakeLast(rejectedFactLimit)
                .ToArray(),
            NestedProject = source.NestedProject with
            {
                NestedProjectPaths = source.NestedProject.NestedProjectPaths
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(6)
                    .ToArray(),
                Reason = Truncate(source.NestedProject.Reason, 600)
            },
            EvidenceRefs = source.EvidenceRefs
                .Distinct(StringComparer.Ordinal)
                .TakeLast(evidenceLimit)
                .ToArray()
        };

    private static string? Truncate(string? value, int maximumLength)
        => string.IsNullOrEmpty(value) || value.Length <= maximumLength
            ? value
            : value[..maximumLength] + " [truncated]";
}
