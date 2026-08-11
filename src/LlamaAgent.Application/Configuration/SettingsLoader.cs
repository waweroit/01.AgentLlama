using System.Text.Json;
using System.Text.Json.Serialization;
using LlamaAgent.Core.Configuration;

namespace LlamaAgent.Application.Configuration;

public static class SettingsLoader
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static LlamaAgentSettings Load(string baseDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        var path = Path.Combine(baseDirectory, "config", "appsettings.json");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("LlamaAgent configuration file was not found.", path);
        }

        var json = File.ReadAllText(path);
        var settings = JsonSerializer.Deserialize<LlamaAgentSettings>(json, Options)
            ?? throw new InvalidDataException("Configuration file contains no settings object.");
        Validate(settings);
        return settings;
    }

    public static string ResolvePath(string baseDirectory, string configuredPath)
        => Path.IsPathRooted(configuredPath)
            ? Path.GetFullPath(configuredPath)
            : Path.GetFullPath(Path.Combine(baseDirectory, configuredPath));

    private static void Validate(LlamaAgentSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (string.IsNullOrWhiteSpace(settings.Llm.Model))
        {
            throw new InvalidDataException("LLM -> Model name cannot be empty.");
        }
        if (!Uri.TryCreate(settings.Llm.BaseUrl, UriKind.Absolute, out var llmUri)
            || llmUri.Scheme is not ("http" or "https"))
        {
            throw new InvalidDataException("LLM -> API URL must be a full HTTP/HTTPS URL, for example http://127.0.0.1:8081/v1.");
        }
        if (settings.Llm.Temperature is < 0 or > 2)
        {
            throw new InvalidDataException("LLM -> Temperature must be in the 0-2 range.");
        }
        if (settings.Llm.TopP is <= 0 or > 1)
        {
            throw new InvalidDataException("LLM -> Top P must be greater than 0 and no greater than 1.");
        }
        ValidateSamplingProfile("Planner", settings.Llm.SamplingProfiles.Planner);
        ValidateSamplingProfile("Executor", settings.Llm.SamplingProfiles.Executor);
        ValidateSamplingProfile("Structured repair", settings.Llm.SamplingProfiles.StructuredRepair);
        ValidateSamplingProfile("Final audit", settings.Llm.SamplingProfiles.FinalAudit);
        ValidateSamplingProfile("Chat", settings.Llm.SamplingProfiles.Chat);
        if (settings.Llm.MaxOutputTokens < 1)
        {
            throw new InvalidDataException("LLM -> Max output tokens must be greater than 0.");
        }
        if (settings.Llm.RequestTimeoutSeconds < 1 || settings.Llm.StartupTimeoutSeconds < 1)
        {
            throw new InvalidDataException("LLM timeouts must be greater than 0 seconds.");
        }
        if (settings.Llm.ManageProcess)
        {
            if (string.IsNullOrWhiteSpace(settings.Llm.ExecutablePath))
            {
                throw new InvalidDataException("LLM -> llama-server program is required when the app manages the server process.");
            }
            if (!Path.IsPathFullyQualified(settings.Llm.ExecutablePath))
            {
                throw new InvalidDataException("LLM -> llama-server program must be a full path to an executable file.");
            }
        }

        if (settings.Agent.MaxTurnsPerStep < 1
            || settings.Agent.MaxCumulativeToolCallsPerStep < 1
            || settings.Agent.MaxStepAttempts < 1
            || settings.Agent.MaxTaskLlmCalls < 1
            || settings.Agent.MaxTaskToolCalls < 1
            || settings.Agent.MaxTaskDurationMinutes < 1)
        {
            throw new InvalidDataException("Agent -> Per-step and whole-task execution budgets must be greater than 0.");
        }
        if (settings.Agent.StructuredDecisionRepairAttempts is < 1 or > 10
            || settings.Agent.MaxInvalidStructuredDecisionRounds is < 1 or > 10
            || settings.Agent.MaxInvalidPrimaryResponseRounds is < 1 or > 20
            || settings.Agent.RepeatedIdenticalToolFailureLimit is < 1 or > 10)
        {
            throw new InvalidDataException("Agent -> Structured response limits have an invalid value.");
        }
        if (settings.Agent.AutomaticRecoveryInitialDelaySeconds is < 0 or > 300
            || settings.Agent.AutomaticRecoveryMaxDelaySeconds is < 1 or > 3600
            || settings.Agent.AutomaticRecoveryMaxDelaySeconds < settings.Agent.AutomaticRecoveryInitialDelaySeconds
            || settings.Agent.AutomaticRecoveryReplanAfterAttempts is < 1 or > 100
            || settings.Agent.AutomaticRecoveryRepeatedPlanLimit is < 1 or > 10
            || settings.Agent.MaxRecoveryAttemptsWithoutProgress is < 1 or > 100)
        {
            throw new InvalidDataException(
                "Agent -> Recovery: initial backoff must be in the 0-300 s range, max backoff must be in the 1-3600 s range and no smaller than the initial value, replan threshold must be in the 1-100 range, repeated recovery plan limit must be in the 1-10 range, and no-progress recovery limit must be in the 1-100 range.");
        }
        if (settings.Agent.RollingHorizonMaxSteps is < 1 or > 10
            || settings.Agent.RollingHorizonMaxSegments is < 1 or > 200
            || settings.Agent.RollingHorizonRepeatedSegmentLimit is < 1 or > 10)
        {
            throw new InvalidDataException(
                "Agent -> Rolling planning: max steps must be in the 1-10 range, max segments in the 1-200 range, and repeated segment limit in the 1-10 range.");
        }
        if (settings.Agent.ParallelLlmCalls != 1 || settings.Agent.ParallelToolCalls != 1)
        {
            throw new InvalidDataException("The agent currently supports exactly one LLM call and one MCP call at a time.");
        }

        var thresholds = settings.Context;
        if (thresholds.ContextSizeOverride < 0
            || thresholds.ReservedOutputTokens < 1
            || thresholds.SafetyMarginTokens < 0
            || thresholds.RecentMessageLimit < 1
            || thresholds.RecentToolResultLimit < 0
            || thresholds.EvidenceLedgerTokenBudget is < 256 or > 32768
            || thresholds.ArtifactRegistryTokenBudget is < 256 or > 16384
            || thresholds.MaxContextRolloversWithoutProgress is < 1 or > 10
            || thresholds.EmergencyToolLimit is < 1 or > 20
            || thresholds.ContinuationPacketMaxChars is < 4096 or > 262144
            || thresholds.PlannerSnapshotMaxChars is < 4096 or > 262144
            || thresholds.PlannerEmergencySnapshotMaxChars is < 2048 or > 131072
            || thresholds.PlannerEmergencySnapshotMaxChars > thresholds.PlannerSnapshotMaxChars
            || thresholds.SemanticMemoryTokenBudget < 0)
        {
            throw new InvalidDataException("Context -> Token and item-count limits contain an invalid negative or zero value.");
        }
        if (!(0 < thresholds.SoftCompressionThreshold
              && thresholds.SoftCompressionThreshold < thresholds.HardCompressionThreshold
              && thresholds.HardCompressionThreshold < thresholds.SessionRolloverThreshold
              && thresholds.SessionRolloverThreshold < thresholds.EmergencyThreshold
              && thresholds.EmergencyThreshold < 1
              && 0 < thresholds.PostRolloverTargetThreshold
              && thresholds.PostRolloverTargetThreshold < thresholds.SessionRolloverThreshold))
        {
            throw new InvalidDataException(
                "Context -> Thresholds must increase in this order: soft compression < hard compression < rollover < emergency threshold < 100%, and post-rollover target must be between 0 and rollover.");
        }

        if (string.IsNullOrWhiteSpace(settings.Storage.DatabasePath)
            || string.IsNullOrWhiteSpace(settings.Storage.BackupDirectory))
        {
            throw new InvalidDataException("Data -> Database path and backup directory cannot be empty.");
        }

        var normalizedServerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in settings.Mcp.Servers)
        {
            if (string.IsNullOrWhiteSpace(server.Name))
            {
                throw new InvalidDataException("MCP -> Every server must have a non-empty name.");
            }
            if (!Uri.TryCreate(server.BaseUrl, UriKind.Absolute, out var serverUri)
                || serverUri.Scheme is not ("http" or "https"))
            {
                throw new InvalidDataException(
                    $"MCP -> Server '{server.Name}' must have a full HTTP/HTTPS URL, for example http://127.0.0.1:5056/mcp.");
            }
            var normalizedName = new string(server.Name
                .Select(character => char.IsLetterOrDigit(character) || character == '_' ? character : '_')
                .ToArray());
            if (!normalizedServerNames.Add(normalizedName))
            {
                throw new InvalidDataException(
                    $"MCP -> Name '{server.Name}' collides with another name after normalization. Use a unique name.");
            }
            if (server.RequestTimeoutSeconds < 1)
            {
                throw new InvalidDataException($"MCP -> Server '{server.Name}' timeout must be greater than 0 seconds.");
            }
            if (server.ReconnectMaxAttempts < 1
                || server.ReconnectInitialDelayMilliseconds < 50
                || server.ReconnectMaxDelayMilliseconds < server.ReconnectInitialDelayMilliseconds)
            {
                throw new InvalidDataException(
                    $"MCP -> Server '{server.Name}' reconnect settings are invalid: attempts >= 1, initial delay >= 50 ms, max delay >= initial delay.");
            }
        }

        var allowedLogLevels = new HashSet<string>(
            ["Trace", "Debug", "Information", "Warning", "Error", "Critical"],
            StringComparer.OrdinalIgnoreCase);
        if (!allowedLogLevels.Contains(settings.Logging.MinimumLevel))
        {
            throw new InvalidDataException("Logs -> Minimum level must be one of: Trace, Debug, Information, Warning, Error, Critical.");
        }
        if (string.IsNullOrWhiteSpace(settings.Logging.LogDirectory))
        {
            throw new InvalidDataException("Logs -> Log directory cannot be empty.");
        }
    }

    private static void ValidateSamplingProfile(
        string profileName,
        LlmSamplingProfileSettings profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.Temperature is < 0 or > 2)
        {
            throw new InvalidDataException(
                $"LLM -> Sampling profiles -> {profileName} temperature must be in the 0-2 range.");
        }
        if (profile.TopP is <= 0 or > 1)
        {
            throw new InvalidDataException(
                $"LLM -> Sampling profiles -> {profileName} Top P must be greater than 0 and no greater than 1.");
        }
    }

    public static void Save(string baseDirectory, LlamaAgentSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        ArgumentNullException.ThrowIfNull(settings);
        Validate(settings);
        var path = Path.Combine(baseDirectory, "config", "appsettings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("Configuration path has no parent directory."));
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(settings, Options));
        File.Move(temporary, path, overwrite: true);
    }
}
