using LlamaAgent.Core.Configuration;

namespace LlamaAgent.Core.Context;

public enum ContextPressure
{
    Normal,
    SoftCompression,
    HardCompression,
    SessionRollover,
    Emergency
}

public sealed record ContextBudget(
    int ContextSize,
    int MaximumInputTokens,
    int CurrentInputTokens,
    double Usage,
    ContextPressure Pressure);

public sealed class ContextBudgetCalculator(ContextSettings settings)
{
    public ContextBudget Calculate(int contextSize, int currentInputTokens)
    {
        if (contextSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(contextSize));
        }

        var maximumInput = contextSize - settings.ReservedOutputTokens - settings.SafetyMarginTokens;
        if (maximumInput <= 0)
        {
            throw new InvalidOperationException("Reserved output and safety margin consume the complete context window.");
        }

        var usage = Math.Max(0, currentInputTokens) / (double)maximumInput;
        var pressure = usage >= settings.EmergencyThreshold
            ? ContextPressure.Emergency
            : usage >= settings.SessionRolloverThreshold
                ? ContextPressure.SessionRollover
                : usage >= settings.HardCompressionThreshold
                    ? ContextPressure.HardCompression
                    : usage >= settings.SoftCompressionThreshold
                        ? ContextPressure.SoftCompression
                        : ContextPressure.Normal;

        return new ContextBudget(contextSize, maximumInput, Math.Max(0, currentInputTokens), usage, pressure);
    }
}
