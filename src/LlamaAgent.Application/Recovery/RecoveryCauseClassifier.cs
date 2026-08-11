using System.Net.Http;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Recovery;

public interface IRecoveryCauseClassifier
{
    RecoveryCause Classify(Exception exception);

    RecoveryCause Classify(string? reason);
}

public sealed class RecoveryCauseClassifier : IRecoveryCauseClassifier
{
    public RecoveryCause Classify(Exception exception)
        => exception switch
        {
            OperationCanceledException => RecoveryCause.Unknown,
            HttpRequestException httpException => Classify(httpException.Message),
            TimeoutException => RecoveryCause.ToolTimeout,
            InvalidDataException invalidData => Classify(invalidData.Message),
            _ => Classify(exception.Message)
        };

    public RecoveryCause Classify(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return RecoveryCause.Unknown;
        }

        var text = reason.ToLowerInvariant();

        // Classify semantic/runtime failures before infrastructure failures. Recovery reasons often
        // contain words such as "model" or "unavailable" while describing a rejected model decision
        // or a missing library member; those must not be mistaken for an unavailable LLM service.
        if (ContainsAny(text, "unknown write", "unknown after restart", "non-idempotent"))
        {
            return RecoveryCause.UnknownWriteOutcome;
        }
        if (ContainsAny(text, "user input", "approval", "human", "manual decision"))
        {
            return RecoveryCause.UserInputRequired;
        }
        if (ContainsAny(
                text,
                "cs0012",
                "cs0115",
                "cs0117",
                "cs0234",
                "cs0246",
                "cs0534",
                "cs0535",
                "cs0738",
                "cs1061",
                "cs1501",
                "cs1503",
                "cs1729",
                "cs7036",
                "missing member",
                "api incompatibility",
                "does not contain a definition",
                "does not implement interface member",
                "no suitable method found to override",
                "no accessible extension method",
                "not available in the version")
            || (ContainsAny(text, "method", "member", "type")
                && ContainsAny(text, "not available", "not found", "does not exist")))
        {
            // A concrete compiler/API signature is more specific than wrapper text such as
            // "repeated tool failure". Prefer API grounding even when recovery has already
            // wrapped the compiler output in a higher-level failure description.
            return RecoveryCause.DependencyApiMismatch;
        }
        if (ContainsAny(
                text,
                "plan references unavailable tool",
                "current mcp catalog does not contain this exact stable tool name"))
        {
            return RecoveryCause.RequirementViolation;
        }
        if (ContainsAny(text, "repeated strategy", "rejected strategy fingerprint", "same strategy", "strategy failure"))
        {
            return RecoveryCause.RepeatedStrategyFailure;
        }
        if (ContainsAny(text, "repeated identical", "same failed tool", "tool failure"))
        {
            return RecoveryCause.RepeatedToolFailure;
        }
        if (ContainsAny(
                text,
                "continue without",
                "no-op",
                "no tool call",
                "no state change",
                "maximum turns per step",
                "cumulative tool-call budget",
                "step is stalled"))
        {
            return RecoveryCause.RepeatedNoOp;
        }
        if (ContainsAny(text, "requirement", "forbidden", "artifact validation", "rejected artifact"))
        {
            return RecoveryCause.RequirementViolation;
        }
        if (ContainsAny(text, "build failed", "compiler", "compilation", "msbuild", "csc"))
        {
            return RecoveryCause.CompilerFailure;
        }
        if (ContainsAny(text, "invalid json", "unsupported decision", "response contains no json", "parse", "native tool_call"))
        {
            return RecoveryCause.LlmInvalidResponse;
        }
        if (ContainsAny(text, "context", "token", "too large", "maximum context"))
        {
            return RecoveryCause.ContextOverflow;
        }
        if (ContainsAny(text, "timeout", "timed out", "deadline"))
        {
            return RecoveryCause.ToolTimeout;
        }
        if (ContainsAny(text, "mcp", "tool service", "tool catalog", "server disconnected"))
        {
            return RecoveryCause.McpUnavailable;
        }

        var identifiesLlmService = ContainsAny(
            text,
            "llama server",
            "llama-server",
            "llm service",
            "model service",
            "chat completion service",
            "chat/completions");
        if (identifiesLlmService
            && ContainsAny(
                text,
                "loading",
                "warming",
                "initializing",
                "unavailable",
                "connection refused",
                "actively refused",
                "503"))
        {
            return ContainsAny(text, "loading", "warming", "initializing")
                ? RecoveryCause.LlmLoading
                : RecoveryCause.LlmUnavailable;
        }

        return RecoveryCause.Unknown;
    }

    public static TaskRuntimePhase MapToPhase(RecoveryCause cause)
        => cause switch
        {
            RecoveryCause.LlmUnavailable or RecoveryCause.LlmLoading => TaskRuntimePhase.WaitingForLlm,
            RecoveryCause.McpUnavailable => TaskRuntimePhase.WaitingForMcp,
            RecoveryCause.UnknownWriteOutcome or RecoveryCause.UserInputRequired => TaskRuntimePhase.WaitingForUser,
            _ => TaskRuntimePhase.Recovering
        };

    public static bool ShouldReplan(RecoveryCause cause)
        => cause is RecoveryCause.DependencyApiMismatch
            or RecoveryCause.RepeatedStrategyFailure
            or RecoveryCause.RequirementViolation
            or RecoveryCause.RepeatedNoOp;

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}
