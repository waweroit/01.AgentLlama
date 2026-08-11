using LlamaAgent.Application.Recovery;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class RecoveryStallClassificationTests
{
    [Theory]
    [InlineData("Maximum turns per step (50) reached.")]
    [InlineData("Cumulative tool-call budget for the step was reached (50/50) across all attempts.")]
    [InlineData("The step is stalled and another identical turn loop would produce no state change.")]
    public void Classify_MapsStepStallsToRepeatedNoOpAndReplan(string reason)
    {
        var cause = new RecoveryCauseClassifier().Classify(reason);

        Assert.Equal(RecoveryCause.RepeatedNoOp, cause);
        Assert.True(RecoveryCauseClassifier.ShouldReplan(cause));
        Assert.Equal(TaskRuntimePhase.Recovering, RecoveryCauseClassifier.MapToPhase(cause));
    }
}
