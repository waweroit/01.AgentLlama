using System.Text.Json;
using System.Text.RegularExpressions;
using LlamaAgent.Application.Artifacts;
using LlamaAgent.Application.Dependencies;
using LlamaAgent.Application.Planning;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Agent;

public static class StepScopePolicy
{
    public static string? GetViolation(
        ActiveTaskState state,
        PlanStep step,
        McpToolDescriptor descriptor,
        string argumentsJson,
        IReadOnlyList<ToolAttemptSummary> stepToolAttempts,
        TaskRequirementContract? requirementContract = null,
        DotNetProjectArtifactState? projectState = null)
    {
        var requiredProjectDirectoryViolation = GetRequiredProjectDirectoryViolation(
            state,
            descriptor,
            argumentsJson,
            requirementContract);
        if (requiredProjectDirectoryViolation is not null)
        {
            return requiredProjectDirectoryViolation;
        }

        var canonicalProjectViolation = GetCanonicalProjectDirectoryViolation(
            step,
            descriptor,
            argumentsJson,
            projectState);
        if (canonicalProjectViolation is not null)
        {
            return canonicalProjectViolation;
        }

        var addDependencyScopeViolation = GetAddDependencyScopeViolation(step, descriptor, argumentsJson);
        if (addDependencyScopeViolation is not null)
        {
            return addDependencyScopeViolation;
        }

        var requiredProjectDirectory = TryGetRequiredProjectDirectory(requirementContract);
        if (HasRejectedProjectLocationAttempt(stepToolAttempts, requiredProjectDirectory)
            && !HasCompletedNestedProjectCleanupAttempt(stepToolAttempts, requiredProjectDirectory)
            && IsProjectWorkBlockedUntilNestedCleanup(descriptor, argumentsJson))
        {
            return "A previous project file/scaffold artifact in this step was rejected because the required project directory is still polluted by a same-name nested project. Further project edits, package commands, or builds will not fix that state. First remove, rename, or move the nested project directory/file with a filesystem command, then verify the project with build evidence before completing the step.";
        }

        if (IsProjectScaffoldStep(step)
            && HasSuccessfulProjectScaffoldEvidence(stepToolAttempts)
            && IsRedundantProjectScaffoldTool(descriptor, argumentsJson))
        {
            var evidenceIds = stepToolAttempts
                .Where(IsSuccessfulProjectScaffoldAttempt)
                .Select(attempt => attempt.Id)
                .Distinct(StringComparer.Ordinal)
                .Take(5)
                .ToArray();
            return "The project scaffold for this step already has objective evidence"
                   + (evidenceIds.Length == 0 ? "." : $": {string.Join(", ", evidenceIds)}.")
                   + " Do not recreate, relist, or re-inspect the same scaffold. Return a complete_step decision for this step and reference the scaffold evidence.";
        }

        if (IsBuildVerificationStep(step)
            && HasSuccessfulBuildEvidence(stepToolAttempts)
            && IsRedundantPostBuildTool(descriptor, argumentsJson))
        {
            var buildEvidenceIds = stepToolAttempts
                .Where(IsSuccessfulBuildAttempt)
                .Select(attempt => attempt.Id)
                .Distinct(StringComparer.Ordinal)
                .Take(5)
                .ToArray();
            return "This build/verification step already has successful build evidence"
                   + (buildEvidenceIds.Length == 0 ? "." : $": {string.Join(", ", buildEvidenceIds)}.")
                   + " Do not recreate, clean, relist, inspect, or edit the project inside the same completed build step. Return complete_step with the build evidence, or revise the plan if a new implementation step is actually required.";
        }

        if (new PlanStepKindClassifier().Classify(step) == PlanStepKind.ApiGrounding
            && descriptor.StableName.Contains("find_project_references", StringComparison.OrdinalIgnoreCase))
        {
            return "find_project_references resolves ProjectReference entries and cannot locate NuGet package assemblies. Use the canonical project's obj/project.assets.json, the global NuGet package folder, search_files/list_directory, or a successful minimal API compile probe instead.";
        }

        if (new PlanStepKindClassifier().Classify(step) == PlanStepKind.ApiGrounding
            && IsRepeatedCompletedPackageMetadataCall(descriptor, argumentsJson, stepToolAttempts, projectState))
        {
            return "This NuGet package/version metadata has already been persisted. inspect_nu_get_package_api is discovery-only here; do not request the same metadata again. Resolve and inspect the real installed DLL from obj/project.assets.json/ResolvedAssemblyPaths, or run a successful minimal API compile probe.";
        }

        if (new PlanStepKindClassifier().Classify(step) == PlanStepKind.ApiGrounding
            && IsExactAssemblyInspectionTool(descriptor)
            && HasRepeatedFailedAssemblyPathInspection(stepToolAttempts)
            && !UsesDeterministicallyResolvedAssemblyPath(argumentsJson, projectState))
        {
            var candidates = projectState?.ResolvedAssemblyPaths.Take(8).ToArray() ?? [];
            return candidates.Length > 0
                ? "Previous assembly inspection paths were invalid. Stop guessing. Retry exact assembly inspection using one of the deterministically resolved paths: " + string.Join(", ", candidates) + "."
                : "Previous assembly inspection paths were invalid. Stop guessing new DLL locations. Read the canonical project's obj/project.assets.json, resolve packageFolders plus compile/runtime/runtimeTargets DLL entries, and only then retry exact assembly inspection; alternatively run a successful minimal API compile probe.";
        }

        if (IsPackageResearchOrAcquisitionStep(step)
            && IsRepeatedCompletedResearchCall(descriptor, argumentsJson, stepToolAttempts))
        {
            return "This exact package/dependency research query or URL already has persisted evidence. Do not repeat the same web/search/open_url request. Use the existing evidence, refine the query toward concrete API usage, inspect the package API, or complete the step.";
        }

        if (IsPackageResearchOrAcquisitionStep(step)
            && HasExcessiveGenericWebResearchWithoutStrongerEvidence(stepToolAttempts)
            && IsRedundantPackageResearchTool(descriptor)
            && !IsConcreteApiResearchToolCall(argumentsJson))
        {
            return "This dependency/API research step already has many web/search evidence refs but no package CLI, public API inspection, or minimal compile evidence. Do not keep issuing generic searches. Use dotnet package search, inspect the selected package/API surface, run a minimal API compile probe, complete with existing evidence, revise the plan, or return blocked.";
        }

        if (IsPackageResearchOrAcquisitionStep(step)
            && RequiresConcreteApiUsageEvidence(state, step)
            && HasBasePackageResearchEvidence(stepToolAttempts)
            && !stepToolAttempts.Any(IsCompletedConcreteApiEvidenceAttempt)
            && IsRedundantPackageResearchTool(descriptor)
            && !IsConcreteApiResearchToolCall(argumentsJson))
        {
            return "Package identity/version evidence is already available, but this task still lacks concrete API usage evidence. Do not continue generic package discovery. Refine the research toward usage examples, public API members/signatures, package API inspection, or a minimal compile experiment that proves how the selected API is called.";
        }

        if (IsPackageResearchOrAcquisitionStep(step)
            && HasSufficientPackageResearchEvidence(state, step, stepToolAttempts)
            && IsRedundantPackageResearchTool(descriptor)
            && (!IsConcreteApiResearchToolCall(argumentsJson)
                || stepToolAttempts.Any(IsCompletedConcreteApiEvidenceAttempt)))
        {
            var evidenceIds = stepToolAttempts
                .Where(attempt => IsCompletedWebResearchAttempt(attempt) || IsCompletedPackageCliAttempt(attempt) || IsCompletedConcreteApiEvidenceAttempt(attempt))
                .Select(attempt => attempt.Id)
                .Distinct(StringComparer.Ordinal)
                .Take(8)
                .ToArray();
            return "This package/dependency step already has enough MCP web/package evidence"
                   + (evidenceIds.Length == 0 ? "." : $": {string.Join(", ", evidenceIds)}.")
                   + " Do not keep searching or opening more URLs. Complete the package step with the evidence, or move to implementation/API inspection if more progress is needed.";
        }

        return null;
    }

    private static string? GetAddDependencyScopeViolation(
        PlanStep step,
        McpToolDescriptor descriptor,
        string argumentsJson)
    {
        if (new PlanStepKindClassifier().Classify(step) != PlanStepKind.AddDependency)
        {
            return null;
        }

        var toolName = descriptor.StableName;
        if (ContainsAny(
                toolName,
                "nu_get_add_package",
                "add_nu_get_package",
                "add_dot_net_package",
                "install_package",
                "nu_get_list_packages",
                "nuget_list_packages",
                "inspect_dot_net_project",
                "dotnet_restore",
                "search_nu_get_package_versions",
                "inspect_nu_get_package_api",
                "search_files",
                "list_directory"))
        {
            return null;
        }

        if (ContainsAny(toolName, "read_text_file", "read_text_range"))
        {
            return ContainsAny(argumentsJson, ".csproj", ".props", ".targets", "project.assets.json", "packages.lock.json")
                ? null
                : "AddDependency is limited to acquiring and verifying the package reference. Do not inspect or edit implementation source in this step. Read the project/package metadata, verify the PackageReference, and complete the step; source work belongs to Implement.";
        }

        if (ContainsAny(toolName, "run_cmd", "run_power_shell"))
        {
            var command = GetCommandText(argumentsJson);
            if (IsPackageAcquisitionOrVerificationCommand(command))
            {
                return null;
            }
        }

        return "AddDependency may only add/restore the dependency and verify the resulting project/package reference. Do not write Program.cs, format source, build, run, or test the application inside this step. After successful package acquisition plus project inspection, complete the step so the dedicated Implement and Build steps receive the correct tools.";
    }

    private static bool IsPackageAcquisitionOrVerificationCommand(string command)
    {
        var normalized = Regex.Replace(command, @"\s+", " ").Trim();
        return Regex.IsMatch(
                   normalized,
                   "(?i)\\bdotnet\\s+add(?:\\s+(?:\"[^\"]+\"|'[^']+'|\\S+\\.csproj))?\\s+package\\b")
               || Regex.IsMatch(
                   normalized,
                   "(?i)\\bdotnet\\s+(?:list(?:\\s+(?:\"[^\"]+\"|'[^']+'|\\S+))?\\s+package|package\\s+list)\\b")
               || Regex.IsMatch(normalized, @"(?i)\bdotnet\s+restore\b")
               || ContainsAny(normalized, "Get-Content", "Select-String")
                  && ContainsAny(normalized, ".csproj", "project.assets.json", "packages.lock.json");
    }

    public static bool IsProjectScaffoldStep(PlanStep step)
    {
        if (step.StepKind == PlanStepKind.ScaffoldProject)
        {
            return true;
        }
        if (step.StepKind is not PlanStepKind.Generic)
        {
            return false;
        }

        var text = step.Title + " " + step.Objective + " " + step.SuccessCriteriaJson;
        var normalized = text.Replace('_', ' ').Replace('-', ' ');
        return (ContainsAny(normalized, "create", "new", "scaffold")
                && ContainsAny(normalized, "project", "console", "csproj", ".net", "dotnet"))
               || ContainsAny(
                   text,
                   "create .net console project",
                   "create .net 10 console project",
                   "create dotnet console project",
                   "create project",
                   "new console project",
                   "scaffold");
    }

    private static bool HasSuccessfulProjectScaffoldEvidence(IReadOnlyList<ToolAttemptSummary> attempts)
        => attempts.Any(IsSuccessfulProjectScaffoldAttempt);

    private static bool IsSuccessfulProjectScaffoldAttempt(ToolAttemptSummary attempt)
        => string.Equals(attempt.Status, "Completed", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(attempt.ArtifactValidation, "Rejected", StringComparison.OrdinalIgnoreCase)
           && (ContainsAny(attempt.ToolName, "create_dot_net_project", "inspect_dot_net_project")
               || ContainsAny(attempt.ArgumentsJson, "dotnet new console", ".csproj"));

    private static bool IsRedundantProjectScaffoldTool(McpToolDescriptor descriptor, string argumentsJson)
        => ContainsAny(
               descriptor.StableName,
               "create_dot_net_project",
               "create_directory",
               "inspect_dot_net_project",
               "list_directory",
               "read_text_file",
               "search_files")
           || (ContainsAny(descriptor.StableName, "run_cmd", "run_power_shell", "start_managed_process")
               && ContainsAny(argumentsJson, "dotnet new console", "dotnet new", "Remove-Item", "rm ", "rmdir", "del "));

    private static bool HasRejectedProjectLocationAttempt(
        IReadOnlyList<ToolAttemptSummary> attempts,
        string? expectedDirectory)
    {
        var nestedDirectory = TryGetSameNameNestedDirectory(expectedDirectory);
        if (nestedDirectory is null)
        {
            return false;
        }

        return attempts.Any(attempt =>
            string.Equals(attempt.ArtifactValidation, "Rejected", StringComparison.OrdinalIgnoreCase)
            && (ContainsAny(attempt.ToolName, "create_dot_net_project")
                || ContainsAny(attempt.ArgumentsJson, ".csproj", "dotnet new"))
            && (ContainsAny(
                    (attempt.Error ?? string.Empty) + " " + (attempt.ResultSummary ?? string.Empty),
                    "nested project",
                    "same-name nested",
                    "required project directory",
                    "required single .net project directory")
                || TargetsDirectory(attempt.ArgumentsJson, nestedDirectory)));
    }

    private static bool HasCompletedNestedProjectCleanupAttempt(
        IReadOnlyList<ToolAttemptSummary> attempts,
        string? expectedDirectory)
    {
        var nestedDirectory = TryGetSameNameNestedDirectory(expectedDirectory);
        if (nestedDirectory is null)
        {
            return false;
        }

        return attempts.Any(attempt =>
            string.Equals(attempt.Status, "Completed", StringComparison.OrdinalIgnoreCase)
            && ContainsAny(attempt.ToolName, "run_cmd", "run_power_shell", "delete_path", "move_path", "rename")
            && ContainsAny(attempt.ArgumentsJson, "Remove-Item", "Rename-Item", "Move-Item", "rm ", "rmdir", "del ", "delete", "move", "rename")
            && TargetsDirectory(attempt.ArgumentsJson, nestedDirectory));
    }

    private static bool IsProjectWorkBlockedUntilNestedCleanup(McpToolDescriptor descriptor, string argumentsJson)
        => ContainsAny(
               descriptor.StableName,
               "create_dot_net_project",
               "clean_dot_net_project",
               "dotnet_build",
               "rebuild_dot_net_project",
               "run_dot_net_project",
               "write_text_file",
               "replace_text",
               "replace_text_in_file",
               "replace_lines",
               "apply_exact_patch")
           || (ContainsAny(descriptor.StableName, "run_cmd", "run_power_shell", "start_managed_process")
               && IsDotNetProjectCommand(argumentsJson));

    private static string? TryGetSameNameNestedDirectory(string? expectedDirectory)
    {
        if (string.IsNullOrWhiteSpace(expectedDirectory))
        {
            return null;
        }

        var expectedName = Path.GetFileName(expectedDirectory);
        return string.IsNullOrWhiteSpace(expectedName)
            ? null
            : TryNormalizeDirectory(Path.Combine(expectedDirectory, expectedName));
    }

    private static bool TargetsDirectory(string argumentsJson, string directory)
    {
        var unescapedArguments = argumentsJson.Replace("\\\\", "\\", StringComparison.Ordinal);
        if (unescapedArguments.Contains(directory, StringComparison.OrdinalIgnoreCase)
            || EnumerateJsonStringValues(argumentsJson).Any(value =>
                value.Contains(directory, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return ExtractCandidatePaths(argumentsJson)
            .Select(TryNormalizePath)
            .Any(path => path is not null && IsUnderOrEqual(path, directory));
    }

    private static bool IsBuildVerificationStep(PlanStep step)
        => new PlanStepKindClassifier().Classify(step) == PlanStepKind.Build;

    private static bool HasSuccessfulBuildEvidence(IReadOnlyList<ToolAttemptSummary> attempts)
        => attempts.Any(IsSuccessfulBuildAttempt);

    private static bool IsSuccessfulBuildAttempt(ToolAttemptSummary attempt)
        => string.Equals(attempt.Status, "Completed", StringComparison.OrdinalIgnoreCase)
           && (ContainsAny(attempt.ToolName, "dotnet_build")
               || (ContainsAny(attempt.ToolName, "run_cmd", "run_power_shell")
                   && ContainsAny(attempt.ArgumentsJson, "dotnet build")));

    private static bool IsRedundantPostBuildTool(McpToolDescriptor descriptor, string argumentsJson)
        => ContainsAny(
               descriptor.StableName,
               "create_dot_net_project",
               "clean_dot_net_project",
               "inspect_dot_net_project",
               "list_directory",
               "search_files",
               "read_text_file",
               "write_text_file",
               "replace_text",
               "replace_text_in_file",
               "replace_lines")
           || ContainsAny(argumentsJson, "dotnet new", ".csproj", "Program.cs");

    private static bool IsPackageResearchOrAcquisitionStep(PlanStep step)
    {
        if (step.StepKind is PlanStepKind.AddDependency or PlanStepKind.DependencyResearch or PlanStepKind.ApiGrounding)
        {
            return true;
        }

        var text = step.Title + " " + step.Objective + " " + step.SuccessCriteriaJson;
        return ContainsAny(text, "package", "packages", "nuget", "dependency", "dependencies", "library", "libraries")
               && ContainsAny(text, "add", "install", "required", "find", "research", "select");
    }

    private static bool HasSufficientPackageResearchEvidence(
        ActiveTaskState state,
        PlanStep step,
        IReadOnlyList<ToolAttemptSummary> attempts)
    {
        if (!HasBasePackageResearchEvidence(attempts))
        {
            return false;
        }

        return !RequiresConcreteApiUsageEvidence(state, step)
               || attempts.Any(IsCompletedConcreteApiEvidenceAttempt);
    }

    private static bool HasBasePackageResearchEvidence(IReadOnlyList<ToolAttemptSummary> attempts)
        => attempts.Count(IsCompletedWebResearchAttempt) >= 2
           && attempts.Any(IsCompletedPackageCliAttempt);

    private static bool HasExcessiveGenericWebResearchWithoutStrongerEvidence(IReadOnlyList<ToolAttemptSummary> attempts)
        => attempts.Count(IsCompletedWebResearchAttempt) >= 8
           && !attempts.Any(IsCompletedPackageCliAttempt)
           && !attempts.Any(IsCompletedConcreteApiEvidenceAttempt);

    private static bool IsCompletedWebResearchAttempt(ToolAttemptSummary attempt)
        => string.Equals(attempt.Status, "Completed", StringComparison.OrdinalIgnoreCase)
           && !attempt.ToolName.Contains("search_files", StringComparison.OrdinalIgnoreCase)
           && ContainsAny(attempt.ToolName, "web", "open_url", "search_web", "internet", "http");

    private static bool IsCompletedPackageCliAttempt(ToolAttemptSummary attempt)
        => string.Equals(attempt.Status, "Completed", StringComparison.OrdinalIgnoreCase)
           && (ContainsAny(
                   attempt.ToolName,
                   "search_nu_get",
                   "inspect_nu_get_package_api",
                   "nu_get_list_packages",
                   "nuget_list_packages")
               || (ContainsAny(attempt.ToolName, "run_cmd", "run_power_shell", "start_managed_process")
                   && ContainsAny(attempt.ArgumentsJson, "dotnet package search", "dotnet add package", "dotnet restore", "nuget")));

    private static bool IsRedundantPackageResearchTool(McpToolDescriptor descriptor)
        => !descriptor.StableName.Contains("search_files", StringComparison.OrdinalIgnoreCase)
           && ContainsAny(descriptor.StableName, "web", "open_url", "search_web", "internet", "http");

    private static bool RequiresConcreteApiUsageEvidence(ActiveTaskState state, PlanStep step)
    {
        var persistedStepKind = step.StepKind;
        if (persistedStepKind is PlanStepKind.DependencyResearch or PlanStepKind.AddDependency)
        {
            return false;
        }

        if (persistedStepKind is not (PlanStepKind.ApiGrounding or PlanStepKind.Generic))
        {
            return false;
        }

        var text = state.Task.NormalizedGoal + " " + step.Title + " " + step.Objective + " " + step.SuccessCriteriaJson;
        return ConcreteApiEvidencePolicy.RequiresConcreteApiUsageEvidence(text);
    }

    private static bool IsCompletedConcreteApiEvidenceAttempt(ToolAttemptSummary attempt)
    {
        if (!string.Equals(attempt.Status, "Completed", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return ConcreteApiEvidencePolicy.IsConcreteApiEvidence(
            attempt.ToolName,
            attempt.ArgumentsJson,
            attempt.ResultSummary);
    }

    private static bool IsRepeatedCompletedResearchCall(
        McpToolDescriptor descriptor,
        string argumentsJson,
        IReadOnlyList<ToolAttemptSummary> attempts)
    {
        if (!IsRedundantPackageResearchTool(descriptor))
        {
            return false;
        }

        var currentKey = NormalizeResearchCallKey(descriptor.StableName, argumentsJson);
        return currentKey.Length > 0
               && attempts.Any(attempt =>
                   string.Equals(attempt.Status, "Completed", StringComparison.OrdinalIgnoreCase)
                   && IsCompletedWebResearchAttempt(attempt)
                   && string.Equals(
                       NormalizeResearchCallKey(attempt.ToolName, attempt.ArgumentsJson),
                       currentKey,
                       StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeResearchCallKey(string toolName, string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var root = document.RootElement;
            foreach (var propertyName in new[] { "query", "url" })
            {
                if (root.TryGetProperty(propertyName, out var property)
                    && property.ValueKind == JsonValueKind.String)
                {
                    var value = property.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        return toolName + ":" + Regex.Replace(value, @"\s+", " ");
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        return toolName + ":" + Regex.Replace(argumentsJson.Trim(), @"\s+", " ");
    }

    private static bool IsConcreteApiResearchToolCall(string argumentsJson)
        => ConcreteApiEvidencePolicy.IsConcreteApiResearchRequest(argumentsJson);

    private static bool IsRepeatedCompletedPackageMetadataCall(
        McpToolDescriptor descriptor,
        string argumentsJson,
        IReadOnlyList<ToolAttemptSummary> attempts,
        DotNetProjectArtifactState? projectState)
    {
        if (!descriptor.StableName.Contains("inspect_nu_get_package_api", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var currentIdentity = ReadPackageIdentity(argumentsJson);
        if (currentIdentity is null)
        {
            return attempts.Any(attempt =>
                string.Equals(attempt.Status, "Completed", StringComparison.OrdinalIgnoreCase)
                && attempt.ToolName.Contains("inspect_nu_get_package_api", StringComparison.OrdinalIgnoreCase));
        }

        if (projectState?.PackageApiMetadata.Any(metadata =>
                string.Equals(metadata.PackageId, currentIdentity.Value.PackageId, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(currentIdentity.Value.Version)
                    || string.IsNullOrWhiteSpace(metadata.Version)
                    || string.Equals(metadata.Version, currentIdentity.Value.Version, StringComparison.OrdinalIgnoreCase))) == true)
        {
            return true;
        }

        return attempts.Any(attempt =>
            string.Equals(attempt.Status, "Completed", StringComparison.OrdinalIgnoreCase)
            && attempt.ToolName.Contains("inspect_nu_get_package_api", StringComparison.OrdinalIgnoreCase)
            && ReadPackageIdentity(attempt.ArgumentsJson) is { } previous
            && string.Equals(previous.PackageId, currentIdentity.Value.PackageId, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(currentIdentity.Value.Version)
                || string.IsNullOrWhiteSpace(previous.Version)
                || string.Equals(previous.Version, currentIdentity.Value.Version, StringComparison.OrdinalIgnoreCase)));
    }

    private static (string PackageId, string? Version)? ReadPackageIdentity(string argumentsJson)
    {
        var packageId = TryReadRootString(argumentsJson, "packageId")
                        ?? TryReadRootString(argumentsJson, "packageName")
                        ?? TryReadRootString(argumentsJson, "package");
        return string.IsNullOrWhiteSpace(packageId)
            ? null
            : (packageId, TryReadRootString(argumentsJson, "version"));
    }

    private static bool IsExactAssemblyInspectionTool(McpToolDescriptor descriptor)
        => ConcreteApiEvidencePolicy.IsExactAssemblyInspectionTool(descriptor.StableName);

    private static bool UsesDeterministicallyResolvedAssemblyPath(
        string argumentsJson,
        DotNetProjectArtifactState? projectState)
    {
        var requestedPath = TryReadRootString(argumentsJson, "assemblyPath")
                            ?? TryReadRootString(argumentsJson, "path");
        return !string.IsNullOrWhiteSpace(requestedPath)
               && projectState?.ResolvedAssemblyPaths.Any(candidate =>
                   IsSamePath(candidate, requestedPath)) == true;
    }

    private static bool HasRepeatedFailedAssemblyPathInspection(IReadOnlyList<ToolAttemptSummary> attempts)
        => attempts.Count(attempt =>
               !string.Equals(attempt.Status, "Completed", StringComparison.OrdinalIgnoreCase)
               && ConcreteApiEvidencePolicy.IsExactAssemblyInspectionTool(attempt.ToolName)
               && ContainsAny(
                   (attempt.Error ?? string.Empty) + " " + (attempt.ResultSummary ?? string.Empty),
                   "path",
                   "file",
                   "not found",
                   "does not exist",
                   "error occurred invoking")) >= 2;

    private static string? GetCanonicalProjectDirectoryViolation(
        PlanStep step,
        McpToolDescriptor descriptor,
        string argumentsJson,
        DotNetProjectArtifactState? projectState)
    {
        var canonicalDirectory = projectState?.ProjectDirectory;
        var stepKind = new PlanStepKindClassifier().Classify(step);
        if (string.IsNullOrWhiteSpace(canonicalDirectory)
            || stepKind is PlanStepKind.ScaffoldProject or PlanStepKind.ApiGrounding or PlanStepKind.Cleanup
            || !MayTouchProjectArtifact(descriptor, argumentsJson))
        {
            return null;
        }

        var explicitProjectPath = TryReadRootString(argumentsJson, "targetPath")
                                  ?? TryReadRootString(argumentsJson, "projectPath")
                                  ?? TryReadRootString(argumentsJson, "projectFilePath");
        var explicitDirectory = string.IsNullOrWhiteSpace(explicitProjectPath)
            ? null
            : TryNormalizeProjectDirectory(explicitProjectPath);
        var hasPredictedDirectory = TryPredictProjectDirectory(
            descriptor,
            argumentsJson,
            out var predictedDirectory);
        if ((explicitDirectory is not null
             && !IsSamePath(explicitDirectory, canonicalDirectory))
            || (hasPredictedDirectory
                && !IsSamePath(predictedDirectory, canonicalDirectory)))
        {
            var actualDirectory = explicitDirectory ?? predictedDirectory;
            return $"The task already has one canonical .NET project directory: {canonicalDirectory}. This tool targets {actualDirectory}. Do not create, modify, restore, build, or run an alternate production project. Use the canonical ProjectFile/ProjectDirectory from ARTIFACT REGISTRY STATE. Temporary compile probes belong only to an ApiGrounding step and must not replace the canonical project.";
        }

        return null;
    }

    private static string? GetRequiredProjectDirectoryViolation(
        ActiveTaskState state,
        McpToolDescriptor descriptor,
        string argumentsJson,
        TaskRequirementContract? requirementContract)
    {
        var expectedDirectory = TryGetRequiredProjectDirectory(requirementContract);
        if (expectedDirectory is null || !MayTouchProjectArtifact(descriptor, argumentsJson))
        {
            return null;
        }

        if (IsCleanupCommandForRequiredProject(argumentsJson, expectedDirectory))
        {
            return null;
        }

        var expectedName = Path.GetFileName(expectedDirectory);
        var expectedParent = TryNormalizeDirectory(Path.GetDirectoryName(expectedDirectory) ?? string.Empty);
        if (TryPredictProjectDirectory(descriptor, argumentsJson, out var predictedDirectory))
        {
            return IsSamePath(predictedDirectory, expectedDirectory)
                ? null
                : BuildRequiredProjectDirectoryViolation(
                    predictedDirectory,
                    expectedDirectory,
                    expectedName);
        }

        foreach (var candidate in ExtractCandidatePaths(argumentsJson))
        {
            var normalized = TryNormalizePath(candidate);
            if (normalized is null)
            {
                continue;
            }

            if (IsSameNameNestedProjectPath(normalized, expectedDirectory))
            {
                return "The task requires project artifacts directly in "
                       + $"{expectedDirectory}, but this tool targets a same-name nested project path: {normalized}. "
                       + "Do not create, write, build, restore, or run files under the nested project directory. "
                       + "Use the required project directory directly, or remove the nested directory first if it already exists.";
            }

            if (expectedParent is not null
                && IsUnderOrEqual(normalized, expectedParent)
                && !IsUnderOrEqual(normalized, expectedDirectory))
            {
                return BuildRequiredProjectDirectoryViolation(
                    normalized,
                    expectedDirectory,
                    expectedName);
            }
        }

        var workingDirectory = TryReadRootString(argumentsJson, "workingDirectory");
        if (workingDirectory is not null
            && IsDotNetProjectCommand(argumentsJson)
            && TryNormalizeDirectory(workingDirectory) is { } normalizedWorkingDirectory
            && !IsSamePath(normalizedWorkingDirectory, expectedDirectory)
            && !IsSamePath(normalizedWorkingDirectory, expectedParent))
        {
            return BuildRequiredProjectDirectoryViolation(
                normalizedWorkingDirectory,
                expectedDirectory,
                expectedName);
        }

        return null;
    }

    private static string? TryGetRequiredProjectDirectory(TaskRequirementContract? requirementContract)
    {
        var pathHint = requirementContract?.RequiredArtifacts
            .Where(artifact => string.Equals(artifact.Id, "artifact-project-directory", StringComparison.Ordinal)
                               && !string.IsNullOrWhiteSpace(artifact.PathHint))
            .Select(artifact => artifact.PathHint)
            .FirstOrDefault();
        return pathHint is null ? null : TryNormalizeDirectory(pathHint);
    }

    private static bool MayTouchProjectArtifact(McpToolDescriptor descriptor, string argumentsJson)
        => ContainsAny(
               descriptor.StableName,
               "create_dot_net_project",
               "create_directory",
               "write_text_file",
               "replace_text",
               "replace_text_in_file",
               "replace_lines",
               "apply_exact_patch",
               "dotnet_build",
               "rebuild_dot_net_project",
               "run_dot_net_project",
               "run_cmd",
               "run_power_shell",
               "start_managed_process")
           && (ContainsAny(
                   descriptor.StableName,
                   "create_dot_net_project",
                   "create_directory",
                   "write_text_file",
                   "replace_text",
                   "replace_text_in_file",
                   "replace_lines",
                   "apply_exact_patch",
                   "dotnet_build",
                   "rebuild_dot_net_project",
                   "run_dot_net_project")
               || IsDotNetProjectCommand(argumentsJson)
               || ContainsAny(argumentsJson, ".csproj", "Program.cs"));

    private static bool IsDotNetProjectCommand(string argumentsJson)
    {
        var commandText = GetCommandText(argumentsJson);
        return ContainsAny(
            argumentsJson + " " + commandText,
            "dotnet new",
            "dotnet add package",
            "dotnet build",
            "dotnet restore",
            "dotnet run",
            "dotnet publish",
            "dotnet clean");
    }

    private static bool IsCleanupCommandForRequiredProject(string argumentsJson, string expectedDirectory)
    {
        if (!ContainsAny(argumentsJson, "Remove-Item", "Rename-Item", "Move-Item", "rm ", "rmdir", "del "))
        {
            return false;
        }

        var expectedName = Path.GetFileName(expectedDirectory);
        if (string.IsNullOrWhiteSpace(expectedName))
        {
            return false;
        }

        var nestedDirectory = TryNormalizeDirectory(Path.Combine(expectedDirectory, expectedName));
        return nestedDirectory is not null
               && ExtractCandidatePaths(argumentsJson)
                   .Select(TryNormalizePath)
                   .Any(path => path is not null && IsUnderOrEqual(path, nestedDirectory));
    }

    private static bool TryPredictProjectDirectory(
        McpToolDescriptor descriptor,
        string argumentsJson,
        out string predictedDirectory)
    {
        predictedDirectory = string.Empty;
        if (ContainsAny(descriptor.StableName, "create_dot_net_project"))
        {
            var projectPath = TryReadRootString(argumentsJson, "projectPath")
                              ?? TryReadRootString(argumentsJson, "projectFilePath")
                              ?? TryReadRootString(argumentsJson, "targetPath");
            if (!string.IsNullOrWhiteSpace(projectPath)
                && TryNormalizeProjectDirectory(projectPath) is { } projectPathDirectory)
            {
                predictedDirectory = projectPathDirectory;
                return true;
            }

            var directory = TryReadRootString(argumentsJson, "directory")
                            ?? TryReadRootString(argumentsJson, "workingDirectory");
            if (!string.IsNullOrWhiteSpace(directory)
                && TryNormalizeDirectory(directory) is { } normalizedDirectory)
            {
                predictedDirectory = normalizedDirectory;
                return true;
            }
        }

        if (!IsDotNetProjectCommand(argumentsJson))
        {
            return false;
        }

        var command = GetCommandText(argumentsJson);
        var workingDirectory = TryReadRootString(argumentsJson, "workingDirectory");
        var normalizedWorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
            ? null
            : TryNormalizeDirectory(workingDirectory);

        if (ContainsAny(command, "dotnet new"))
        {
            var output = TryReadCliOption(command, "--output", "-o");
            if (!string.IsNullOrWhiteSpace(output))
            {
                predictedDirectory = NormalizeCommandPath(output, normalizedWorkingDirectory) ?? output;
                return TryNormalizeDirectory(predictedDirectory) is { } normalized
                       && (predictedDirectory = normalized).Length > 0;
            }

            if (normalizedWorkingDirectory is not null)
            {
                predictedDirectory = normalizedWorkingDirectory;
                return true;
            }
        }

        var commandProjectPath = ExtractCommandPathTokens(command)
            .Select(TryNormalizeProjectDirectory)
            .FirstOrDefault(path => path is not null);
        if (commandProjectPath is not null)
        {
            predictedDirectory = commandProjectPath;
            return true;
        }

        if (normalizedWorkingDirectory is not null
            && ContainsAny(command, "dotnet add package", "dotnet build", "dotnet restore", "dotnet run", "dotnet publish", "dotnet clean"))
        {
            predictedDirectory = normalizedWorkingDirectory;
            return true;
        }

        return false;
    }

    private static string BuildRequiredProjectDirectoryViolation(
        string actualPath,
        string expectedDirectory,
        string expectedName)
        => "The task has a required single project directory: "
           + $"{expectedDirectory}. This tool targets or would create project artifacts at {actualPath}. "
           + "Do not create alternate sibling project folders and do not create a same-name nested directory such as "
           + $"{expectedName}\\{expectedName}. Use only the required directory. When a project generator supports an explicit output path, set it to the required directory.";

    private static string GetCommandText(string argumentsJson)
        => string.Join(
            " ",
            new[]
            {
                TryReadRootString(argumentsJson, "fileName"),
                TryReadRootString(argumentsJson, "command"),
                TryReadRootString(argumentsJson, "arguments")
            }.Where(value => !string.IsNullOrWhiteSpace(value)));

    private static string? TryReadCliOption(string command, params string[] optionNames)
    {
        var tokens = CommandTokenRegex.Matches(command)
            .Select(match => match.Groups["quoted"].Success
                ? match.Groups["quoted"].Value
                : match.Groups["bare"].Value)
            .ToArray();
        for (var index = 0; index < tokens.Length; index++)
        {
            var token = tokens[index];
            foreach (var optionName in optionNames)
            {
                if (string.Equals(token, optionName, StringComparison.OrdinalIgnoreCase))
                {
                    return index + 1 < tokens.Length ? tokens[index + 1] : null;
                }

                var prefix = optionName + "=";
                if (token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return token[prefix.Length..];
                }
            }
        }

        return null;
    }

    private static string? NormalizeCommandPath(string value, string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var combined = Path.IsPathFullyQualified(value)
            ? value
            : workingDirectory is null
                ? value
                : Path.Combine(workingDirectory, value);
        return TryNormalizeDirectory(combined);
    }

    private static IEnumerable<string> ExtractCandidatePaths(string argumentsJson)
    {
        var paths = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return paths;
            }

            var root = document.RootElement;
            foreach (var propertyName in PathArgumentPropertyNames)
            {
                if (root.TryGetProperty(propertyName, out var property)
                    && property.ValueKind == JsonValueKind.String
                    && property.GetString() is { } value
                    && Path.IsPathFullyQualified(value))
                {
                    paths.Add(value);
                }
            }

            foreach (var propertyName in CommandArgumentPropertyNames)
            {
                if (root.TryGetProperty(propertyName, out var property)
                    && property.ValueKind == JsonValueKind.String
                    && property.GetString() is { } command)
                {
                    paths.AddRange(ExtractCommandPathTokens(command));
                }
            }
        }
        catch (JsonException)
        {
            paths.AddRange(ExtractCommandPathTokens(argumentsJson));
        }

        return paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IEnumerable<string> ExtractCommandPathTokens(string command)
    {
        foreach (Match match in CommandTokenRegex.Matches(command))
        {
            var token = match.Groups["quoted"].Success
                ? match.Groups["quoted"].Value
                : match.Groups["bare"].Value;
            token = token.Trim().Trim('`', '\'', '"', ',', ';');
            if (token.Length == 0 || IsShellOperator(token))
            {
                continue;
            }

            if (token.StartsWith("--project=", StringComparison.OrdinalIgnoreCase))
            {
                token = token["--project=".Length..];
            }
            else if (token.StartsWith("--output=", StringComparison.OrdinalIgnoreCase))
            {
                token = token["--output=".Length..];
            }

            if (Path.IsPathFullyQualified(token))
            {
                yield return token;
            }
        }
    }

    private static bool IsShellOperator(string token)
        => token is "&&" or "||" or "&" or "|" or ">" or ">>" or "<" or ";";

    private static IEnumerable<string> EnumerateJsonStringValues(string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            return Enumerate(document.RootElement).ToArray();
        }
        catch (JsonException)
        {
            return [];
        }

        static IEnumerable<string> Enumerate(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        foreach (var value in Enumerate(property.Value))
                        {
                            yield return value;
                        }
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        foreach (var value in Enumerate(item))
                        {
                            yield return value;
                        }
                    }
                    break;
                case JsonValueKind.String:
                    if (!string.IsNullOrWhiteSpace(element.GetString()))
                    {
                        yield return element.GetString()!;
                    }
                    break;
            }
        }
    }

    private static string? TryReadRootString(string argumentsJson, string propertyName)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty(propertyName, out var node)
                   && node.ValueKind == JsonValueKind.String
                   && !string.IsNullOrWhiteSpace(node.GetString())
                ? node.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? TryNormalizeProjectDirectory(string value)
    {
        var candidate = value.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(value)
            : value;
        return string.IsNullOrWhiteSpace(candidate) ? null : TryNormalizeDirectory(candidate);
    }

    private static string? TryNormalizeDirectory(string value)
    {
        try
        {
            return TrimTrailingSeparators(Path.GetFullPath(value.Trim().Trim('`', '\'', '"', '.', ',', ';')));
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static string? TryNormalizePath(string value)
    {
        try
        {
            return Path.GetFullPath(value.Trim().Trim('`', '\'', '"', '.', ',', ';'));
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsSameNameNestedProjectPath(string path, string expectedDirectory)
    {
        var expectedName = Path.GetFileName(expectedDirectory);
        if (string.IsNullOrWhiteSpace(expectedName))
        {
            return false;
        }

        var nestedDirectory = TryNormalizeDirectory(Path.Combine(expectedDirectory, expectedName));
        return nestedDirectory is not null && IsUnderOrEqual(path, nestedDirectory);
    }

    private static bool IsUnderOrEqual(string path, string directory)
    {
        var normalizedPath = TrimTrailingSeparators(Path.GetFullPath(path));
        var normalizedDirectory = TrimTrailingSeparators(Path.GetFullPath(directory));
        return string.Equals(normalizedPath, normalizedDirectory, StringComparison.OrdinalIgnoreCase)
               || normalizedPath.StartsWith(
                   normalizedDirectory + Path.DirectorySeparatorChar,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSamePath(string? left, string? right)
        => left is not null
           && right is not null
           && string.Equals(
               TrimTrailingSeparators(Path.GetFullPath(left)),
               TrimTrailingSeparators(Path.GetFullPath(right)),
               StringComparison.OrdinalIgnoreCase);

    private static string TrimTrailingSeparators(string path)
    {
        var root = Path.GetPathRoot(path) ?? string.Empty;
        while (path.Length > root.Length
               && (path[^1] == Path.DirectorySeparatorChar || path[^1] == Path.AltDirectorySeparatorChar))
        {
            path = path[..^1];
        }

        return path;
    }

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] PathArgumentPropertyNames =
    [
        "path",
        "directory",
        "workingDirectory",
        "projectPath",
        "projectFilePath",
        "targetPath",
        "sourcePath",
        "destinationPath",
        "assemblyPath",
        "outputPath",
        "executablePath"
    ];

    private static readonly string[] CommandArgumentPropertyNames =
    [
        "command",
        "script",
        "arguments"
    ];

    private static readonly Regex CommandTokenRegex = new(
        @"""(?<quoted>[^""]*)""|'(?<quoted>[^']*)'|(?<bare>\S+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
}

