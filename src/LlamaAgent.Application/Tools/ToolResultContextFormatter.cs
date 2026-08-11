using LlamaAgent.Core.Agent;

namespace LlamaAgent.Application.Tools;

public interface IToolResultContextFormatter
{
    string Format(
        string evidenceId,
        McpToolDescriptor descriptor,
        McpToolResult result,
        EvidenceTrustLevel trustLevel,
        ConstraintValidationResult artifactValidation,
        ToolResponseFormat responseFormat = ToolResponseFormat.Detailed);
}

public sealed class ToolResultContextFormatter : IToolResultContextFormatter
{
    public string Format(
        string evidenceId,
        McpToolDescriptor descriptor,
        McpToolResult result,
        EvidenceTrustLevel trustLevel,
        ConstraintValidationResult artifactValidation,
        ToolResponseFormat responseFormat = ToolResponseFormat.Detailed)
    {
        var validationRepairInstruction = artifactValidation.Violations.Any(violation =>
            string.Equals(violation.RequirementId, "artifact-project-directory", StringComparison.Ordinal))
            ? "Remove or relocate the same-name nested project directory/file before retrying build, runtime verification, or step completion."
            : "The file must be corrected before build, runtime verification, or step completion.";
        var validationContext = artifactValidation.Accepted
            ? string.Empty
            : Environment.NewLine
              + "ARTIFACT VALIDATION: Rejected"
              + Environment.NewLine
              + string.Join(Environment.NewLine, artifactValidation.Violations.Select(violation => "- " + violation.Description))
              + Environment.NewLine
              + validationRepairInstruction;
        var resultContext = responseFormat == ToolResponseFormat.Concise
                            && !result.IsError
                            && artifactValidation.Accepted
            ? BuildConciseResult(result.ResultForContext)
            : result.ResultForContext;
        return $"""
            TOOL RESULT
            EvidenceId: {evidenceId}
            Tool: {descriptor.StableName}
            IsError: {result.IsError}
            EvidenceTrustLevel: {trustLevel}
            {resultContext}{validationContext}
            """;
    }

    private static string BuildConciseResult(string value)
    {
        var firstLine = value
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.Trim();
        if (string.IsNullOrWhiteSpace(firstLine))
        {
            return "Result summary: completed without textual output.";
        }

        const int maximumLength = 500;
        return firstLine.Length <= maximumLength
            ? "Result summary: " + firstLine
            : "Result summary: " + firstLine[..maximumLength] + " [truncated; request response_format=detailed if exact output is needed]";
    }
}
