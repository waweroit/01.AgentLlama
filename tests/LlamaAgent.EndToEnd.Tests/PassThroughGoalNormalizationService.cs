using LlamaAgent.Application.Planning;

namespace LlamaAgent.EndToEnd.Tests;

internal sealed class PassThroughGoalNormalizationService : IGoalNormalizationService
{
    public static PassThroughGoalNormalizationService Instance { get; } = new();

    private PassThroughGoalNormalizationService()
    {
    }

    public Task<string> NormalizeAsync(string originalGoal, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(originalGoal);
        return Task.FromResult(originalGoal.Trim());
    }
}
