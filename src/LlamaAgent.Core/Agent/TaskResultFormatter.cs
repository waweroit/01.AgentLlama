using System.Text;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Core.Agent;

public static class TaskResultFormatter
{
    public static string Format(ActiveTaskState state)
        => Format(state, [new PlanSegmentHistory(state.Plan, state.Steps)]);

    public static string Format(
        ActiveTaskState state,
        IReadOnlyList<PlanSegmentHistory> history)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(history);

        var orderedHistory = history
            .OrderBy(segment => segment.Plan.SegmentNumber)
            .ThenBy(segment => segment.Plan.Version)
            .ToArray();
        var allSteps = orderedHistory
            .SelectMany(segment => segment.Steps.Select(step => (segment.Plan, Step: step)))
            .ToArray();
        var completedSteps = allSteps.Count(item => item.Step.Status == PlanStepStatus.Completed);
        var totalSteps = allSteps.Length;
        var finalSummary = allSteps
            .Where(item => !string.IsNullOrWhiteSpace(item.Step.ResultSummary))
            .OrderByDescending(item => item.Plan.SegmentNumber)
            .ThenByDescending(item => item.Step.Sequence)
            .Select(item => item.Step.ResultSummary)
            .FirstOrDefault();

        var builder = new StringBuilder();
        builder.AppendLine($"Status: {state.Task.Status}");
        builder.AppendLine($"Task: {state.Task.Title}");
        builder.AppendLine($"Workspace: {state.Task.WorkspacePath}");
        builder.AppendLine($"Segments: {orderedHistory.Length}");
        builder.AppendLine($"Progress: {completedSteps}/{totalSteps} steps completed");

        if (state.Task.FinishedAt is DateTimeOffset finishedAt)
        {
            builder.AppendLine($"Finished: {finishedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        }

        if (!string.IsNullOrWhiteSpace(state.Task.FailureReason))
        {
            builder.AppendLine($"Reason: {state.Task.FailureReason}");
        }

        if (!string.IsNullOrWhiteSpace(finalSummary))
        {
            builder.AppendLine();
            builder.AppendLine("Final result:");
            builder.AppendLine(finalSummary.Trim());
        }

        foreach (var segment in orderedHistory)
        {
            builder.AppendLine();
            builder.AppendLine(
                $"Segment {segment.Plan.SegmentNumber} — {segment.Plan.SegmentGoal ?? segment.Plan.Goal} "
                + $"[plan v{segment.Plan.Version}, final={segment.Plan.IsFinalSegment}]");
            foreach (var step in segment.Steps.OrderBy(step => step.Sequence))
            {
                builder.Append($"{step.Sequence}. [{step.Status}] {step.Title}");
                var detail = step.ResultSummary ?? step.LastError;
                if (!string.IsNullOrWhiteSpace(detail))
                {
                    builder.AppendLine();
                    builder.Append("   ");
                    builder.Append(detail.Trim().Replace(Environment.NewLine, Environment.NewLine + "   ", StringComparison.Ordinal));
                }
                builder.AppendLine();
            }
        }

        return builder.ToString().TrimEnd();
    }

    public static string BuildCompletionLogSummary(ActiveTaskState state, string completionMessage)
        => BuildCompletionLogSummary(
            state,
            completionMessage,
            [new PlanSegmentHistory(state.Plan, state.Steps)]);

    public static string BuildCompletionLogSummary(
        ActiveTaskState state,
        string completionMessage,
        IReadOnlyList<PlanSegmentHistory> history)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(history);
        var finalSummary = history
            .OrderByDescending(segment => segment.Plan.SegmentNumber)
            .ThenByDescending(segment => segment.Plan.Version)
            .SelectMany(segment => segment.Steps.OrderByDescending(step => step.Sequence))
            .Where(step => !string.IsNullOrWhiteSpace(step.ResultSummary))
            .Select(step => step.ResultSummary!.Trim())
            .FirstOrDefault();

        var summary = string.IsNullOrWhiteSpace(finalSummary)
            ? completionMessage.Trim()
            : finalSummary;
        return $"Task completed: {state.Task.Id}; segments={history.Count}; workspace={state.Task.WorkspacePath}; result={summary}";
    }
}
