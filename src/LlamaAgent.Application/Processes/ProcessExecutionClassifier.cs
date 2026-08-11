using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Processes;

public enum ProcessExecutionKind
{
    Finite,
    Interactive,
    ContinuousSampling,
    Service,
    UiApplication
}

public interface IProcessExecutionClassifier
{
    ProcessExecutionKind Classify(
        PlanStepKind stepKind,
        string commandText,
        string? goalContext = null);

    bool RequiresNonBlockingLaunch(ProcessExecutionKind kind);
}

public sealed class ProcessExecutionClassifier : IProcessExecutionClassifier
{
    public ProcessExecutionKind Classify(
        PlanStepKind stepKind,
        string commandText,
        string? goalContext = null)
    {
        var text = (goalContext ?? string.Empty) + " " + commandText;
        if (ContainsAny(text, "winforms", "wpf", "gui", "window", "desktop app"))
        {
            return ProcessExecutionKind.UiApplication;
        }
        if (ContainsAny(text, "server", "watch", "serve", "listen", "daemon", "web app"))
        {
            return ProcessExecutionKind.Service;
        }
        if (ContainsAny(text, "continuous", "sampling", "poll", "monitor", "temperature")
            && stepKind == PlanStepKind.RuntimeVerify)
        {
            return ProcessExecutionKind.ContinuousSampling;
        }
        if (ContainsAny(text, "readline", "console input", "send input", "press key", "interactive"))
        {
            return ProcessExecutionKind.Interactive;
        }

        return ProcessExecutionKind.Finite;
    }

    public bool RequiresNonBlockingLaunch(ProcessExecutionKind kind)
        => kind is ProcessExecutionKind.Interactive
            or ProcessExecutionKind.ContinuousSampling
            or ProcessExecutionKind.Service
            or ProcessExecutionKind.UiApplication;

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}
