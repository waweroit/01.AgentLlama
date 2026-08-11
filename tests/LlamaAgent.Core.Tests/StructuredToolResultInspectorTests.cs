using LlamaAgent.Core.Agent;

namespace LlamaAgent.Core.Tests;

public sealed class StructuredToolResultInspectorTests
{
    [Theory]
    [InlineData("{\"success\":false}", "success=false")]
    [InlineData("{\"matched\":false}", "matched=false")]
    [InlineData("{\"exitCode\":1}", "exitCode=1")]
    [InlineData("{\"result\":{\"timedOut\":true},\"matched\":true}", "timedOut=true")]
    [InlineData("{\"errorCode\":\"TEXT_NOT_FOUND\"}", "errorCode=TEXT_NOT_FOUND")]
    public void Assess_ClassifiesCommonStructuredFailures(string json, string expectedReason)
    {
        var assessment = StructuredToolResultInspector.Assess(json);

        Assert.True(assessment.IsFailure);
        Assert.Equal(expectedReason, assessment.Reason);
    }

    [Theory]
    [InlineData("{\"success\":true}")]
    [InlineData("{\"result\":{\"timedOut\":false,\"exitCode\":0},\"matched\":true}")]
    [InlineData("plain text result")]
    public void Assess_DoesNotInventFailureForSuccessfulOrUnstructuredResults(string value)
    {
        var assessment = StructuredToolResultInspector.Assess(value);

        Assert.False(assessment.IsFailure);
        Assert.Null(assessment.Reason);
    }
}
