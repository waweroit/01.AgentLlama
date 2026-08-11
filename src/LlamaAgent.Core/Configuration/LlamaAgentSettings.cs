using System.ComponentModel;
using System.Globalization;

namespace LlamaAgent.Core.Configuration;

public enum McpWritePermissionMode
{
    Ask,
    WorkspaceSafe,
    AllowAll,
    DenyAll
}

public enum PlanningMode
{
    FullPlan,
    RollingHorizon
}

[TypeConverter(typeof(ExpandableObjectConverter))]
public sealed class LlamaAgentSettings
{
    [DisplayName("LLM - model and API")]
    [Description("llama-server connection, model selection, generation parameters, and optional server process management.")]
    public LlmSettings Llm { get; set; } = new();

    [DisplayName("Agent - task execution")]
    [Description("Agent loop limits, automatic recovery, and checkpoint rules.")]
    public AgentRuntimeSettings Agent { get; set; } = new();

    [DisplayName("Context - tokens and rollover")]
    [Description("Context budget, compression thresholds, and when a new agent session is created.")]
    public ContextSettings Context { get; set; } = new();

    [DisplayName("MCP - tool servers")]
    [Description("MCP server list, endpoints, timeouts, and reconnect settings.")]
    public McpSettings Mcp { get; set; } = new();

    [DisplayName("Data - SQLite and backups")]
    [Description("SQLite database path, backup directory, and WAL mode.")]
    public StorageSettings Storage { get; set; } = new();

    [DisplayName("Logs - level and diagnostics")]
    [Description("Logging level, file directory, and optional full LLM/MCP traffic logging.")]
    public LoggingSettings Logging { get; set; } = new();
}

[TypeConverter(typeof(ExpandableObjectConverter))]
public sealed class LlmSettings
{
    [Category("1. Connection")]
    [DisplayName("API URL")]
    [Description("Base URL for the OpenAI-compatible API. For current llama.cpp: http://127.0.0.1:8081/v1. Changes require an application restart.")]
    public string BaseUrl { get; set; } = "http://127.0.0.1:8081/v1";

    [Category("1. Connection")]
    [DisplayName("Model name")]
    [Description("Model identifier returned by the /v1/models endpoint, for example qwen3-coder-30b. Changes require an application restart.")]
    public string Model { get; set; } = "qwen3-coder-30b";

    [Category("1. Connection")]
    [DisplayName("API key")]
    [Description("Optional Bearer token. Usually empty for local llama.cpp.")]
    [PasswordPropertyText(true)]
    public string ApiKey { get; set; } = string.Empty;

    [Category("1. Connection")]
    [DisplayName("Request timeout [s]")]
    [Description("Maximum wait time for a model response, in seconds. For large local models, 300-900 seconds is recommended.")]
    public int RequestTimeoutSeconds { get; set; } = 600;

    [Category("2. Generation")]
    [DisplayName("Temperature")]
    [Description("Response randomness. For coding, 0.1-0.3 is typical. A value of 0 gives more deterministic responses.")]
    public double Temperature { get; set; } = 0.2;

    [Category("2. Generation")]
    [DisplayName("Top P")]
    [Description("Nucleus sampling threshold. Typical coding value: 0.8. Must be greater than 0 and no greater than 1.")]
    public double TopP { get; set; } = 0.8;

    [Category("2. Generation")]
    [DisplayName("Sampling profiles")]
    [Description("Role-specific temperature and Top P values for planning, execution, structured repair, final audit, and normal chat.")]
    public LlmSamplingProfilesSettings SamplingProfiles { get; set; } = new();

    [Category("2. Generation")]
    [DisplayName("Max output tokens")]
    [Description("Maximum number of tokens generated in one call. Larger values reduce the available input budget.")]
    public int MaxOutputTokens { get; set; } = 4096;

    [Category("3. llama-server process")]
    [DisplayName("Start server from app")]
    [Description("False: start llama-server manually. True: the app starts the executable configured in llama-server program. Changes require a restart.")]
    [RefreshProperties(RefreshProperties.All)]
    public bool ManageProcess { get; set; }

    [Category("3. llama-server process")]
    [DisplayName("llama-server program")]
    [Description("Full path to llama-server.exe. Used only when Start server from app is True.")]
    public string ExecutablePath { get; set; } = string.Empty;

    [Category("3. llama-server process")]
    [DisplayName("Process arguments")]
    [Description("Arguments passed to llama-server.exe, for example model, port, ctx-size, n-gpu-layers, and flash-attn.")]
    public string Arguments { get; set; } = string.Empty;

    [Category("3. llama-server process")]
    [DisplayName("Working directory")]
    [Description("Working directory for the llama-server process. It can stay empty when full paths are used for the executable and model.")]
    public string WorkingDirectory { get; set; } = string.Empty;

    [Category("3. llama-server process")]
    [DisplayName("Startup timeout [s]")]
    [Description("How many seconds the app waits for a managed llama-server process to start responding.")]
    public int StartupTimeoutSeconds { get; set; } = 60;

    [Category("3. llama-server process")]
    [DisplayName("Stop server with agent")]
    [Description("Applies only to a process started by this app. It does not close a manually started server.")]
    public bool ShutdownWithAgent { get; set; } = true;

    public override string ToString() => $"{Model} @ {BaseUrl}";
}

[TypeConverter(typeof(ExpandableObjectConverter))]
public sealed class LlmSamplingProfilesSettings
{
    [DisplayName("Planner")]
    public LlmSamplingProfileSettings Planner { get; set; } = new() { Temperature = 0.3, TopP = 0.9 };

    [DisplayName("Executor")]
    public LlmSamplingProfileSettings Executor { get; set; } = new() { Temperature = 0.15, TopP = 0.8 };

    [DisplayName("Structured repair")]
    public LlmSamplingProfileSettings StructuredRepair { get; set; } = new() { Temperature = 0.0, TopP = 0.7 };

    [DisplayName("Final audit")]
    public LlmSamplingProfileSettings FinalAudit { get; set; } = new() { Temperature = 0.1, TopP = 0.8 };

    [DisplayName("Chat")]
    public LlmSamplingProfileSettings Chat { get; set; } = new() { Temperature = 0.5, TopP = 0.9 };

    public override string ToString() => "Planner / Executor / Repair / Audit / Chat";
}

[TypeConverter(typeof(ExpandableObjectConverter))]
public sealed class LlmSamplingProfileSettings
{
    [DisplayName("Temperature")]
    [Description("Sampling temperature used for this call purpose. Must be between 0 and 2.")]
    public double Temperature { get; set; }

    [DisplayName("Top P")]
    [Description("Nucleus sampling threshold used for this call purpose. Must be greater than 0 and no greater than 1.")]
    public double TopP { get; set; } = 0.8;

    public override string ToString() => $"temp={Temperature:0.##}, top_p={TopP:0.##}";
}

[TypeConverter(typeof(ExpandableObjectConverter))]
public sealed class AgentRuntimeSettings
{
    [Category("1. Limits")]
    [DisplayName("Max turns per step")]
    [Description("Maximum number of consecutive model responses in one step attempt. After the limit is reached, automatic recovery starts a fresh attempt or changes the plan; Resume is not required.")]
    public int MaxTurnsPerStep { get; set; } = 20;

    [Category("1. Limits")]
    [DisplayName("Max cumulative tool calls per step")]
    [Description("Hard safety budget for persisted MCP calls in one plan step across all recovery sessions and attempts. Reaching it forces recovery/replanning instead of starting another full turn loop. Recommended: 50.")]
    public int MaxCumulativeToolCallsPerStep { get; set; } = 25;

    [Category("1. Limits")]
    [DisplayName("Max step attempts")]
    [Description("Current-step attempt threshold after which automatic recovery forces a strategy or plan change. This is not a whole-task limit.")]
    public int MaxStepAttempts { get; set; } = 10;

    [Category("1. Limits")]
    [DisplayName("Max LLM calls per task")]
    [Description("Hard whole-task budget for LLM completions across planning, execution, repair, audit, rollover, and recovery sessions. This total budget does not reset when progress is detected.")]
    public int MaxTaskLlmCalls { get; set; } = 150;

    [Category("1. Limits")]
    [DisplayName("Max tool calls per task")]
    [Description("Hard whole-task budget for dispatched MCP tool calls across all sessions. This total budget does not reset when progress is detected.")]
    public int MaxTaskToolCalls { get; set; } = 250;

    [Category("1. Limits")]
    [DisplayName("Max task duration [min]")]
    [Description("Maximum elapsed task runtime in minutes. Reaching the budget pauses the task for review instead of continuing automatic recovery.")]
    public int MaxTaskDurationMinutes { get; set; } = 180;
    [Category("2. Rolling planning")]
    [DisplayName("Planning mode")]
    [Description("FullPlan: one full plan is created at the start. RollingHorizon: the agent plans only the nearest segment and creates the next one from real progress.")]
    public PlanningMode PlanningMode { get; set; } = PlanningMode.FullPlan;

    [Category("2. Rolling planning")]
    [DisplayName("Max steps per segment")]
    [Description("Upper limit for steps in one rolling-plan segment. The planner should use 1-3 steps for simple tasks and at most this value for larger stages. Recommended: 5.")]
    public int RollingHorizonMaxSteps { get; set; } = 5;

    [Category("2. Rolling planning")]
    [DisplayName("Max segment count")]
    [Description("Segment threshold before recovery forces a strategy change. With automatic recovery enabled, this does not stop the whole task. Recommended: 30.")]
    public int RollingHorizonMaxSegments { get; set; } = 12;

    [Category("2. Rolling planning")]
    [DisplayName("Repeated segment limit")]
    [Description("How many consecutive similar segments make runtime treat the strategy as looped and start automatic recovery with replan. Resume is not required. Recommended: 2.")]
    public int RollingHorizonRepeatedSegmentLimit { get; set; } = 10;

    [Category("2. Rolling planning")]
    [DisplayName("New session after segment")]
    [Description("After a segment completes, write a progress snapshot and start a fresh LLM session for the next segment. Recommended: True.")]
    public bool RolloverOnPlanSegment { get; set; } = true;

    [Category("2. Rolling planning")]
    [DisplayName("Final goal audit")]
    [Description("Before Completed status, the model audits the whole goal, step results, evidence, and open issues. If the goal is not satisfied, another segment is generated.")]
    public bool FinalGoalAuditEnabled { get; set; } = true;

    [Category("2. Structured responses")]
    [DisplayName("JSON decision repair attempts")]
    [Description("How many times the agent can ask the model to repair an invalid JSON decision within one turn. Two repairs mean at most three parse attempts before the current primary-response round ends. Recommended: 2.")]
    public int StructuredDecisionRepairAttempts { get; set; } = 2;

    [Category("2. Structured responses")]
    [DisplayName("Max invalid decision rounds")]
    [Description("How many consecutive rounds without a valid JSON decision end the current attempt and start automatic recovery. With recovery enabled, the task continues without Resume. Recommended: 3.")]
    public int MaxInvalidStructuredDecisionRounds { get; set; } = 3;

    [Category("2. Structured responses")]
    [DisplayName("Max invalid primary responses")]
    [Description("How many consecutive primary-model responses without JSON and without a native tool_call trigger recovery. The auxiliary repair model response does not reset this counter. Recommended: 3.")]
    public int MaxInvalidPrimaryResponseRounds { get; set; } = 3;

    [Category("2. Structured responses")]
    [DisplayName("Identical tool failure limit")]
    [Description("How many identical failed calls to the same tool with the same arguments cause runtime to reject another repeat and force a strategy change. Recommended: 2.")]
    public int RepeatedIdenticalToolFailureLimit { get; set; } = 2;

    [Category("1. Limits")]
    [DisplayName("Parallel LLM calls")]
    [Description("The current architecture intentionally allows exactly one LLM call at a time.")]
    [ReadOnly(true)]
    public int ParallelLlmCalls { get; set; } = 1;

    [Category("1. Limits")]
    [DisplayName("Parallel tool calls")]
    [Description("The current architecture intentionally runs exactly one MCP tool at a time.")]
    [ReadOnly(true)]
    public int ParallelToolCalls { get; set; } = 1;

    [Category("2. Restart and recovery")]
    [DisplayName("Auto-resume")]
    [Description("After an application restart, the agent finds interrupted tasks and starts recovery.")]
    public bool AutoResume { get; set; } = true;

    [Category("2. Restart and recovery")]
    [DisplayName("Confirm before resume")]
    [Description("When True, resuming a task after restart should require a user decision.")]
    public bool ResumeRequiresConfirmation { get; set; }

    [Category("2. Restart and recovery")]
    [DisplayName("Automatic runtime recovery")]
    [Description("When True, model, validation, plan, context, and transient infrastructure errors do not require manual Resume. The agent creates a recovery session, changes strategy, and continues until completion or user interruption.")]
    public bool AutomaticRecoveryEnabled { get; set; } = true;

    [Category("2. Restart and recovery")]
    [DisplayName("Recovery - initial backoff [s]")]
    [Description("Delay before the first automatic recovery attempt. Later delays grow up to the configured maximum.")]
    public int AutomaticRecoveryInitialDelaySeconds { get; set; } = 1;

    [Category("2. Restart and recovery")]
    [DisplayName("Recovery - max backoff [s]")]
    [Description("Maximum delay between automatic recovery attempts. This is not a limit on attempt count.")]
    public int AutomaticRecoveryMaxDelaySeconds { get; set; } = 30;

    [Category("2. Restart and recovery")]
    [DisplayName("Recovery - replan after attempts")]
    [Description("How many consecutive recovery attempts without finishing the current strategy cause runtime to replace the active segment with a new plan. This does not stop the task.")]
    public int AutomaticRecoveryReplanAfterAttempts { get; set; } = 2;

    [Category("2. Restart and recovery")]
    [DisplayName("Recovery - repeated plan limit")]
    [Description("How many consecutive semantically similar recovery plans may be created without measurable completed work or artifact progress. Reaching the limit pauses the task instead of creating another equivalent plan with new step IDs.")]
    public int AutomaticRecoveryRepeatedPlanLimit { get; set; } = 2;

    [Category("2. Restart and recovery")]
    [DisplayName("Max recovery attempts without progress")]
    [Description("Maximum consecutive automatic recovery attempts with the same durable progress fingerprint. The counter resets when completed work, artifact state, evidence, compiler/test outcome, or plan fingerprint changes. After the limit, the task enters PausedNeedsReview.")]
    public int MaxRecoveryAttemptsWithoutProgress { get; set; } = 5;
    [Category("3. Checkpoints")]
    [DisplayName("Checkpoint before tool")]
    [Description("Writes task state just before sending an MCP call. Recommended: True.")]
    public bool CheckpointBeforeToolCall { get; set; } = true;

    [Category("3. Checkpoints")]
    [DisplayName("Checkpoint after tool")]
    [Description("Writes state and result after an MCP call completes. Recommended: True.")]
    public bool CheckpointAfterToolCall { get; set; } = true;

    [Category("4. MCP permissions")]
    [DisplayName("Write-capable tools")]
    [Description("WorkspaceSafe: automatically allow non-destructive local build/test/restore and writes proven to stay inside the task workspace; ask for destructive, external, unknown, or out-of-workspace effects. Ask: always show a decision dialog for write-capable tools. AllowAll and DenyAll apply globally.")]
    public McpWritePermissionMode McpWritePermissionMode { get; set; } = McpWritePermissionMode.AllowAll;

    [Category("4. MCP permissions")]
    [DisplayName("Automatically allowed tools")]
    [Description("List of stable names or patterns separated by semicolons, commas, or newlines. * replaces any fragment, for example local__list_directory;local__read_*. Matching tools do not show a dialog even in Ask mode.")]
    public string AutoAllowedMcpTools { get; set; } = string.Empty;

    public override string ToString()
        => $"{MaxTurnsPerStep} turns/step, {MaxStepAttempts} attempts, plan: {PlanningMode}, MCP: {McpWritePermissionMode}";
}

[TypeConverter(typeof(ExpandableObjectConverter))]
public sealed class ContextSettings
{
    [Category("1. Size")]
    [DisplayName("Context size override")]
    [Description("0: read context size from llama.cpp. A positive value forces a manual limit and should match the server --ctx-size setting.")]
    public int ContextSizeOverride { get; set; }

    [Category("1. Size")]
    [DisplayName("Reserved output [tokens]")]
    [Description("Part of the context window reserved for the next model response. Usually the same as Max output tokens.")]
    public int ReservedOutputTokens { get; set; } = 4096;

    [Category("1. Size")]
    [DisplayName("Safety margin [tokens]")]
    [Description("Extra margin that protects against differences between local token counting and the server.")]
    public int SafetyMarginTokens { get; set; } = 1024;

    [Category("2. Usage thresholds")]
    [DisplayName("Soft compression")]
    [Description("After this context usage is exceeded, the agent removes less important items. Enter a percentage, for example 72%.")]
    [TypeConverter(typeof(PercentageDoubleConverter))]
    public double SoftCompressionThreshold { get; set; } = 0.72;

    [Category("2. Usage thresholds")]
    [DisplayName("Hard compression")]
    [Description("Threshold for more aggressive context reduction. Must be higher than soft compression. Enter a percentage, for example 84%.")]
    [TypeConverter(typeof(PercentageDoubleConverter))]
    public double HardCompressionThreshold { get; set; } = 0.84;

    [Category("2. Usage thresholds")]
    [DisplayName("Session rollover")]
    [Description("After this threshold is reached, the agent writes a continuation packet and starts a new session while continuing the same step. Enter a percentage, for example 90%.")]
    [TypeConverter(typeof(PercentageDoubleConverter))]
    public double SessionRolloverThreshold { get; set; } = 0.90;

    [Category("2. Usage thresholds")]
    [DisplayName("Emergency threshold")]
    [Description("Last safety threshold before context overflow. Must be higher than rollover and lower than 100%.")]
    [TypeConverter(typeof(PercentageDoubleConverter))]
    public double EmergencyThreshold { get; set; } = 0.96;

    [Category("2. Usage thresholds")]
    [DisplayName("Post-rollover target")]
    [Description("After a session rollover, runtime compacts the reconstructed prompt toward this usage level before sending another model request. Recommended: 60-65%.")]
    [TypeConverter(typeof(PercentageDoubleConverter))]
    public double PostRolloverTargetThreshold { get; set; } = 0.65;

    [Category("3. Context contents")]
    [DisplayName("Recent messages")]
    [Description("Maximum number of newest messages kept directly in the active context.")]
    public int RecentMessageLimit { get; set; } = 12;

    [Category("3. Context contents")]
    [DisplayName("Recent tool results")]
    [Description("Maximum number of newest MCP results kept directly in the active context.")]
    public int RecentToolResultLimit { get; set; } = 6;

    [Category("3. Context contents")]
    [DisplayName("Evidence ledger budget [tokens]")]
    [Description("Maximum approximate token budget for the step-specific evidence ledger added to an executor prompt. Full evidence remains persisted in SQLite.")]
    public int EvidenceLedgerTokenBudget { get; set; } = 6000;

    [Category("3. Context contents")]
    [DisplayName("Artifact registry budget [tokens]")]
    [Description("Maximum approximate token budget for the compact artifact registry state added to an executor prompt. Full artifact metadata remains persisted in SQLite.")]
    public int ArtifactRegistryTokenBudget { get; set; } = 3000;

    [Category("3. Context contents")]
    [DisplayName("Max rollovers without progress")]
    [Description("Maximum consecutive context rollovers for the same plan step and durable progress fingerprint. A changed artifact/evidence fingerprint resets the counter.")]
    public int MaxContextRolloversWithoutProgress { get; set; } = 2;

    [Category("3. Context contents")]
    [DisplayName("Emergency tool limit")]
    [Description("Maximum number of highest-ranked tool definitions retained when emergency context packing is required after rollover.")]
    public int EmergencyToolLimit { get; set; } = 5;

    [Category("3. Context contents")]
    [DisplayName("Max continuation packet [chars]")]
    [Description("Hard limit for the flat packet passed to a new session. Previous continuation packets are not nested. Recommended: 32768.")]
    public int ContinuationPacketMaxChars { get; set; } = 32768;

    [Category("3. Context contents")]
    [DisplayName("Max planner snapshot [chars]")]
    [Description("Maximum valid JSON progress-state size passed to the RollingHorizon planner and final audit. Recommended: 24000.")]
    public int PlannerSnapshotMaxChars { get; set; } = 24000;

    [Category("3. Context contents")]
    [DisplayName("Emergency planner snapshot [chars]")]
    [Description("Smaller snapshot variant used automatically when the full planner request exceeds the available token budget. Recommended: 8000.")]
    public int PlannerEmergencySnapshotMaxChars { get; set; } = 8000;

    [Category("3. Context contents")]
    [DisplayName("Memory budget [tokens]")]
    [Description("Maximum number of tokens allocated to semantic memory attached to the current context.")]
    public int SemanticMemoryTokenBudget { get; set; } = 1500;

    public override string ToString() => $"rollover {SessionRolloverThreshold:P0}, reserve {ReservedOutputTokens} tokens";
}

[TypeConverter(typeof(ExpandableObjectConverter))]
public sealed class StorageSettings
{
    [Category("SQLite")]
    [DisplayName("Database file")]
    [Description("Path to SQLite. Relative paths are resolved from the llama-agent.exe directory. Changes require an application restart.")]
    public string DatabasePath { get; set; } = "data\\llama-agent.db";

    [Category("SQLite")]
    [DisplayName("Backup directory")]
    [Description("Automatic SQLite backup directory. Relative paths are resolved from the llama-agent.exe directory. Changes require a restart.")]
    public string BackupDirectory { get; set; } = "data\\backups";

    [Category("SQLite")]
    [DisplayName("Enable WAL mode")]
    [Description("Write-Ahead Logging improves SQLite resilience and concurrency. Recommended: True.")]
    public bool EnableWal { get; set; } = true;

    public override string ToString() => DatabasePath;
}

[TypeConverter(typeof(ExpandableObjectConverter))]
public sealed class McpSettings
{
    [Category("MCP servers")]
    [DisplayName("Server list")]
    [Description("Click the ellipsis button on the right to add, remove, or edit MCP servers. Every server name must be unique. Changes require an application restart.")]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Content)]
    public List<McpServerSettings> Servers { get; set; } = [];

    public override string ToString()
    {
        var enabled = Servers.Count(server => server.Enabled);
        return $"{enabled}/{Servers.Count} active servers";
    }
}

[TypeConverter(typeof(ExpandableObjectConverter))]
public sealed class McpServerSettings
{
    [Category("1. Server")]
    [DisplayName("Name")]
    [Description("Short unique name used in stable tool names, for example local__server_info.")]
    public string Name { get; set; } = "local";

    [Category("1. Server")]
    [DisplayName("MCP URL")]
    [Description("Full Streamable HTTP endpoint URL, for example http://127.0.0.1:5056/mcp.")]
    public string BaseUrl { get; set; } = "http://127.0.0.1:5056/mcp";

    [Category("1. Server")]
    [DisplayName("API key")]
    [Description("Optional Bearer token. Usually empty for a local server.")]
    [PasswordPropertyText(true)]
    public string ApiKey { get; set; } = string.Empty;

    [Category("1. Server")]
    [DisplayName("Enabled")]
    [Description("A disabled server remains in configuration, but is not connected or added to the tool catalog.")]
    public bool Enabled { get; set; } = true;

    [Category("2. Timeout and reconnect")]
    [DisplayName("Request timeout [s]")]
    [Description("Maximum duration for one MCP request, in seconds.")]
    public int RequestTimeoutSeconds { get; set; } = 120;

    [Category("2. Timeout and reconnect")]
    [DisplayName("Max reconnect attempts")]
    [Description("Total number of attempts after transient operation errors. A value of 1 means no additional retries.")]
    public int ReconnectMaxAttempts { get; set; } = 5;

    [Category("2. Timeout and reconnect")]
    [DisplayName("Initial delay [ms]")]
    [Description("Initial exponential-backoff delay before the next connection attempt.")]
    public int ReconnectInitialDelayMilliseconds { get; set; } = 500;

    [Category("2. Timeout and reconnect")]
    [DisplayName("Max delay [ms]")]
    [Description("Upper bound for exponential-backoff delay between connection attempts.")]
    public int ReconnectMaxDelayMilliseconds { get; set; } = 15000;

    public override string ToString() => $"{Name}: {(Enabled ? "active" : "disabled")} - {BaseUrl}";
}

[TypeConverter(typeof(ExpandableObjectConverter))]
public sealed class LoggingSettings
{
    [Category("1. Basic")]
    [DisplayName("Minimum level")]
    [Description("Lowest level of messages written to logs. Available: Trace, Debug, Information, Warning, Error, Critical.")]
    [TypeConverter(typeof(LogLevelNameConverter))]
    public string MinimumLevel { get; set; } = "Information";

    [Category("1. Basic")]
    [DisplayName("Log directory")]
    [Description("Directory for .log and .jsonl files. Relative paths are resolved from the llama-agent.exe directory. Changes require a restart.")]
    public string LogDirectory { get; set; } = "data\\logs";

    [Category("2. Diagnostics")]
    [DisplayName("Full LLM traffic")]
    [Description("Writes full LLM requests and responses. This can create large files and include prompt contents. Enable only for diagnostics.")]
    public bool LogRawLlmTraffic { get; set; }

    [Category("2. Diagnostics")]
    [DisplayName("Full MCP traffic")]
    [Description("Writes full MCP requests and responses. This can include tool data and create large files. Enable only for diagnostics.")]
    public bool LogRawMcpTraffic { get; set; }

    public override string ToString() => $"{MinimumLevel}, {LogDirectory}";
}

public sealed class LogLevelNameConverter : StringConverter
{
    private static readonly StandardValuesCollection Values = new(new[]
    {
        "Trace",
        "Debug",
        "Information",
        "Warning",
        "Error",
        "Critical"
    });

    public override bool GetStandardValuesSupported(ITypeDescriptorContext? context) => true;

    public override bool GetStandardValuesExclusive(ITypeDescriptorContext? context) => true;

    public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context) => Values;
}

public sealed class PercentageDoubleConverter : DoubleConverter
{
    public override bool CanConvertFrom(ITypeDescriptorContext? context, Type sourceType)
        => sourceType == typeof(string) || base.CanConvertFrom(context, sourceType);

    public override object? ConvertFrom(
        ITypeDescriptorContext? context,
        CultureInfo? culture,
        object value)
    {
        if (value is string text)
        {
            culture ??= CultureInfo.CurrentCulture;
            var trimmed = text.Trim();
            var hasPercentSign = trimmed.EndsWith('%');
            if (hasPercentSign)
            {
                trimmed = trimmed[..^1].Trim();
            }

            if (double.TryParse(trimmed, NumberStyles.Float, culture, out var parsed))
            {
                return hasPercentSign || parsed > 1d ? parsed / 100d : parsed;
            }
        }

        return base.ConvertFrom(context, culture, value);
    }

    public override object? ConvertTo(
        ITypeDescriptorContext? context,
        CultureInfo? culture,
        object? value,
        Type destinationType)
    {
        if (destinationType == typeof(string) && value is double percentage)
        {
            return percentage.ToString("P0", culture ?? CultureInfo.CurrentCulture);
        }

        return base.ConvertTo(context, culture, value, destinationType);
    }
}

