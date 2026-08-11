using LlamaAgent.Core.Agent;

namespace LlamaAgent.Application.Dependencies;

public interface IPackageResearchEvidenceValidator
{
    string? Validate(
        string context,
        IReadOnlyList<RollingToolOutcome> referencedOutcomes);
}

public sealed class PackageResearchEvidenceValidator(
    IDependencyApiGroundingService? apiGroundingService = null) : IPackageResearchEvidenceValidator
{
    private readonly IDependencyApiGroundingService _apiGroundingService = apiGroundingService ?? new DependencyApiGroundingService();

    public string? Validate(
        string context,
        IReadOnlyList<RollingToolOutcome> referencedOutcomes)
    {
        if (referencedOutcomes.Count == 0)
        {
            return "Package/dependency research requires persisted objective evidence.";
        }
        if (!referencedOutcomes.Any(IsResearchEvidence))
        {
            return "Research evidence must come from web/docs/package search/API inspection/minimal compile evidence.";
        }
        if (!_apiGroundingService.HasConcreteApiEvidence(context, referencedOutcomes))
        {
            return "Concrete API usage evidence is required before implementation.";
        }

        return null;
    }

    private static bool IsResearchEvidence(RollingToolOutcome outcome)
    {
        var text = outcome.ToolName + " " + outcome.ResultSummary;
        return string.Equals(outcome.Status, "Completed", StringComparison.OrdinalIgnoreCase)
               && (ContainsAny(text, "open_url", "web", "http", "nuget", "package search", "public api", "dotnet build")
                   || ConcreteApiEvidencePolicy.IsConcreteApiEvidence(outcome.ToolName, string.Empty, outcome.ResultSummary));
    }

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}
