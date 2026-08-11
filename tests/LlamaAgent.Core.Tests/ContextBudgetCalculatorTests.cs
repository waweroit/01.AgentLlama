using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Context;

namespace LlamaAgent.Core.Tests;

public sealed class ContextBudgetCalculatorTests
{
    [Theory]
    [InlineData(1000, ContextPressure.Normal)]
    [InlineData(20000, ContextPressure.SoftCompression)]
    [InlineData(23300, ContextPressure.HardCompression)]
    [InlineData(24900, ContextPressure.SessionRollover)]
    [InlineData(26600, ContextPressure.Emergency)]
    public void Calculate_ClassifiesConfiguredThresholds(int inputTokens, ContextPressure expected)
    {
        var settings = new ContextSettings
        {
            ReservedOutputTokens = 4096,
            SafetyMarginTokens = 1024,
            SoftCompressionThreshold = 0.72,
            HardCompressionThreshold = 0.84,
            SessionRolloverThreshold = 0.90,
            EmergencyThreshold = 0.96
        };
        var calculator = new ContextBudgetCalculator(settings);

        var result = calculator.Calculate(32768, inputTokens);

        Assert.Equal(27648, result.MaximumInputTokens);
        Assert.Equal(expected, result.Pressure);
    }

    [Fact]
    public void Calculate_RejectsContextConsumedByReservations()
    {
        var calculator = new ContextBudgetCalculator(new ContextSettings
        {
            ReservedOutputTokens = 4096,
            SafetyMarginTokens = 1024
        });

        Assert.Throws<InvalidOperationException>(() => calculator.Calculate(4096, 0));
    }
}
