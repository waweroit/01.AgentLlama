using System.Text.Json;
using LlamaAgent.Application.Dependencies;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Artifacts;

public interface IArtifactRegistry
{
    Task<IReadOnlyList<TaskArtifact>> LoadCurrentAsync(
        string taskRunId,
        CancellationToken cancellationToken);

    Task<DotNetProjectArtifactState> LoadDotNetProjectStateAsync(
        string taskRunId,
        CancellationToken cancellationToken);

    Task RecordToolResultAsync(
        ActiveTaskState state,
        PlanStep step,
        McpToolDescriptor descriptor,
        string argumentsJson,
        McpToolResult result,
        string evidenceRef,
        CancellationToken cancellationToken);
}

public sealed record DotNetProjectArtifactState(
    string? ProjectDirectory,
    string? ProjectFile,
    string? ProjectName,
    string? TargetFramework,
    string? EntrypointPath,
    IReadOnlyList<PackageReferenceArtifactState> PackageReferences,
    IReadOnlyList<PackageApiMetadataArtifactState> PackageApiMetadata,
    IReadOnlyList<string> ResolvedAssemblyPaths,
    IReadOnlyList<RejectedApiFact> RejectedApiFacts,
    NestedProjectArtifactState NestedProject,
    string? SourceFingerprint,
    IReadOnlyList<string> EvidenceRefs);

public sealed record PackageApiMetadataArtifactState(
    string PackageId,
    string? Version,
    bool DiscoveryOnly,
    IReadOnlyList<string> EvidenceRefs);

public sealed record PackageReferenceArtifactState(
    string PackageId,
    string? Version,
    IReadOnlyList<string> EvidenceRefs);

public sealed record NestedProjectArtifactState(
    bool HasNestedProjectPollution,
    IReadOnlyList<string> NestedProjectPaths,
    string? Reason);

public sealed class ArtifactRegistry(IAgentStateStore stateStore) : IArtifactRegistry
{
    public Task<IReadOnlyList<TaskArtifact>> LoadCurrentAsync(
        string taskRunId,
        CancellationToken cancellationToken)
        => stateStore.LoadCurrentArtifactsAsync(taskRunId, cancellationToken);

    public async Task<DotNetProjectArtifactState> LoadDotNetProjectStateAsync(
        string taskRunId,
        CancellationToken cancellationToken)
    {
        var artifacts = await LoadCurrentAsync(taskRunId, cancellationToken).ConfigureAwait(false);
        var project = artifacts.LastOrDefault(artifact =>
            string.Equals(artifact.ArtifactType, "DotNetProject", StringComparison.OrdinalIgnoreCase));
        var projectFile = ReadMetadataString(project?.MetadataJson, "projectFile");
        var projectDirectory = ReadMetadataString(project?.MetadataJson, "projectDirectory")
                               ?? project?.CanonicalPath;
        var sourceFiles = artifacts
            .Where(artifact => string.Equals(artifact.ArtifactType, "SourceFile", StringComparison.OrdinalIgnoreCase))
            .Select(artifact => artifact.CanonicalPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var entrypoint = artifacts
                             .Where(artifact => string.Equals(artifact.ArtifactType, "SourceFile", StringComparison.OrdinalIgnoreCase))
                             .Select(artifact => ReadMetadataString(artifact.MetadataJson, "entrypointPath") ?? artifact.CanonicalPath)
                             .FirstOrDefault(path => path.EndsWith("Program.cs", StringComparison.OrdinalIgnoreCase))
                         ?? ReadMetadataString(project?.MetadataJson, "entrypointPath");
        var packages = artifacts
            .Where(artifact => string.Equals(artifact.ArtifactType, "PackageReference", StringComparison.OrdinalIgnoreCase))
            .Select(artifact => new PackageReferenceArtifactState(
                ReadMetadataString(artifact.MetadataJson, "packageId") ?? artifact.CanonicalPath,
                ReadMetadataString(artifact.MetadataJson, "packageVersion"),
                ReadMetadataArray(artifact.MetadataJson, "evidenceRefs")))
            .Where(package => !string.IsNullOrWhiteSpace(package.PackageId))
            .DistinctBy(package => package.PackageId, StringComparer.OrdinalIgnoreCase)
            .OrderBy(package => package.PackageId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var packageApiMetadata = artifacts
            .Where(artifact => string.Equals(artifact.ArtifactType, "PackageApiMetadata", StringComparison.OrdinalIgnoreCase))
            .Select(artifact => new PackageApiMetadataArtifactState(
                ReadMetadataString(artifact.MetadataJson, "packageId") ?? artifact.CanonicalPath,
                ReadMetadataString(artifact.MetadataJson, "packageVersion"),
                ReadMetadataBool(artifact.MetadataJson, "discoveryOnly"),
                ReadMetadataArray(artifact.MetadataJson, "evidenceRefs")))
            .Where(metadata => !string.IsNullOrWhiteSpace(metadata.PackageId))
            .DistinctBy(metadata => metadata.PackageId + "|" + metadata.Version, StringComparer.OrdinalIgnoreCase)
            .OrderBy(metadata => metadata.PackageId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var directPackageIds = packages
            .Select(package => package.PackageId)
            .Where(packageId => !string.IsNullOrWhiteSpace(packageId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var resolvedAssemblyPaths = artifacts
            .Where(artifact => string.Equals(artifact.ArtifactType, "AssemblyResolution", StringComparison.OrdinalIgnoreCase))
            .SelectMany(artifact => ReadMetadataArray(artifact.MetadataJson, "assemblyPaths"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(path => directPackageIds.Any(packageId => IsAssemblyFromPackage(path, packageId)))
            .ThenByDescending(path => directPackageIds.Any(packageId => AssemblyNameMatchesPackage(path, packageId)))
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToArray();
        var verifiedApiText = string.Join(
            " ",
            artifacts
                .Where(artifact => string.Equals(artifact.ArtifactType, "ApiFacts", StringComparison.OrdinalIgnoreCase))
                .Select(artifact => artifact.MetadataJson));
        var rejectedApiFacts = artifacts
            .Where(artifact => string.Equals(artifact.ArtifactType, "RejectedApiFacts", StringComparison.OrdinalIgnoreCase))
            .SelectMany(artifact => ReadRejectedApiFacts(artifact.MetadataJson))
            .Where(fact => !verifiedApiText.Contains(fact.Symbol, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(fact => fact.Symbol, StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToArray();
        var nestedArtifacts = artifacts
            .Where(artifact => string.Equals(artifact.ArtifactType, "NestedProjectState", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var nestedPaths = nestedArtifacts
            .SelectMany(artifact => ReadMetadataArray(artifact.MetadataJson, "nestedProjectPaths"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var evidenceRefs = artifacts
            .SelectMany(artifact => ReadMetadataArray(artifact.MetadataJson, "evidenceRefs"))
            .Distinct(StringComparer.Ordinal)
            .TakeLast(30)
            .ToArray();

        return new DotNetProjectArtifactState(
            projectDirectory,
            projectFile,
            ReadMetadataString(project?.MetadataJson, "projectName")
            ?? (string.IsNullOrWhiteSpace(projectFile) ? null : Path.GetFileNameWithoutExtension(projectFile)),
            ReadMetadataString(project?.MetadataJson, "targetFramework"),
            entrypoint,
            packages,
            packageApiMetadata,
            resolvedAssemblyPaths,
            rejectedApiFacts,
            new NestedProjectArtifactState(
                nestedArtifacts.Length > 0 || nestedPaths.Length > 0,
                nestedPaths,
                nestedArtifacts.LastOrDefault() is { } nested
                    ? ReadMetadataString(nested.MetadataJson, "reason")
                    : null),
            CreateSourceFingerprint(projectFile, sourceFiles, packages),
            evidenceRefs);
    }

    public async Task RecordToolResultAsync(
        ActiveTaskState state,
        PlanStep step,
        McpToolDescriptor descriptor,
        string argumentsJson,
        McpToolResult result,
        string evidenceRef,
        CancellationToken cancellationToken)
    {
        var detected = DotNetProjectArtifactDetector.Detect(
            state.Task.Id,
            descriptor,
            argumentsJson,
            result,
            evidenceRef,
            step.StepKind,
            state.Task.WorkspacePath);
        var current = await LoadCurrentAsync(state.Task.Id, cancellationToken).ConfigureAwait(false);
        var canonicalProject = current.FirstOrDefault(artifact =>
            string.Equals(artifact.ArtifactType, "DotNetProject", StringComparison.OrdinalIgnoreCase));

        foreach (var originalArtifact in detected)
        {
            if (result.IsError
                && !string.Equals(originalArtifact.ArtifactType, "RejectedApiFacts", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var artifact = originalArtifact;
            if (canonicalProject is not null
                && string.Equals(artifact.ArtifactType, "DotNetProject", StringComparison.OrdinalIgnoreCase)
                && !SamePath(canonicalProject.CanonicalPath, artifact.CanonicalPath))
            {
                artifact = artifact with { ArtifactType = "AlternateDotNetProject" };
            }

            await stateStore.UpsertTaskArtifactAsync(artifact, cancellationToken).ConfigureAwait(false);
            if (string.Equals(artifact.ArtifactType, "DotNetProject", StringComparison.OrdinalIgnoreCase))
            {
                canonicalProject = artifact;
            }
        }
    }

    private static bool SamePath(string left, string right)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static bool IsAssemblyFromPackage(string assemblyPath, string packageId)
    {
        var normalizedPath = assemblyPath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        var marker = Path.DirectorySeparatorChar + packageId + Path.DirectorySeparatorChar;
        return normalizedPath.Contains(marker, StringComparison.OrdinalIgnoreCase);
    }

    private static bool AssemblyNameMatchesPackage(string assemblyPath, string packageId)
    {
        var assemblyName = Path.GetFileNameWithoutExtension(assemblyPath);
        return string.Equals(
            NormalizeIdentity(assemblyName),
            NormalizeIdentity(packageId),
            StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeIdentity(string value)
        => new(value.Where(char.IsLetterOrDigit).ToArray());

    private static string? CreateSourceFingerprint(
        string? projectFile,
        IReadOnlyList<string> sourceFiles,
        IReadOnlyList<PackageReferenceArtifactState> packages)
    {
        var value = string.Join(
            "\n",
            new[] { projectFile ?? string.Empty }
                .Concat(sourceFiles)
                .Concat(packages.Select(package => package.PackageId + "=" + package.Version)));
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)))
            .ToLowerInvariant();
    }

    private static string? ReadMetadataString(string? json, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty(propertyName, out var node)
                   && node.ValueKind == JsonValueKind.String
                ? node.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyList<string> ReadMetadataArray(string? json, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty(propertyName, out var node)
                   && node.ValueKind == JsonValueKind.Array
                ? node.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString() ?? string.Empty)
                    .Where(item => item.Length > 0)
                    .Take(100)
                    .ToArray()
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
    private static bool ReadMetadataBool(string? json, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty(propertyName, out var node)
                   && node.ValueKind is JsonValueKind.True or JsonValueKind.False
                   && node.GetBoolean();
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static IReadOnlyList<RejectedApiFact> ReadRejectedApiFacts(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("facts", out var facts)
                || facts.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return facts.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.Object)
                .Select(item => new RejectedApiFact(
                    item.TryGetProperty("symbol", out var symbol) ? symbol.GetString() ?? string.Empty : string.Empty,
                    item.TryGetProperty("declaringType", out var declaringType) && declaringType.ValueKind == JsonValueKind.String
                        ? declaringType.GetString()
                        : null,
                    item.TryGetProperty("compilerCode", out var compilerCode) ? compilerCode.GetString() ?? string.Empty : string.Empty,
                    item.TryGetProperty("reason", out var reason) ? reason.GetString() ?? string.Empty : string.Empty))
                .Where(fact => !string.IsNullOrWhiteSpace(fact.Symbol))
                .Take(100)
                .ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

public static class DotNetProjectArtifactDetector
{
    public static IReadOnlyList<TaskArtifact> Detect(
        string taskRunId,
        McpToolDescriptor descriptor,
        string argumentsJson,
        McpToolResult result,
        string evidenceRef,
        PlanStepKind? stepKind = null,
        string? workspacePath = null)
    {
        var now = DateTimeOffset.UtcNow;
        var artifacts = new List<TaskArtifact>();
        var text = descriptor.StableName + " " + argumentsJson + " " + result.ResultForContext + " " + result.FullResult;

        if (TryFindProjectPath(text, argumentsJson) is { } projectPath)
        {
            var projectDirectory = Path.GetDirectoryName(projectPath) ?? projectPath;
            var projectArtifactType = stepKind == PlanStepKind.ApiGrounding
                ? "ApiProbeProject"
                : "DotNetProject";
            artifacts.Add(Create(
                taskRunId,
                projectArtifactType,
                projectDirectory,
                new
                {
                    projectFile = projectPath,
                    projectDirectory,
                    projectName = Path.GetFileNameWithoutExtension(projectPath),
                    targetFramework = TryReadTargetFramework(text),
                    entrypointPath = TryFindEntrypointPath(text, projectDirectory),
                    packageReferences = ExtractPackageReferences(text),
                    evidenceRefs = new[] { evidenceRef },
                    tool = descriptor.StableName
                },
                now));
        }

        foreach (var sourcePath in ExtractWindowsPaths(text)
                     .Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .Take(20))
        {
            var isEntrypoint = sourcePath.EndsWith("Program.cs", StringComparison.OrdinalIgnoreCase);
            artifacts.Add(Create(
                taskRunId,
                stepKind == PlanStepKind.ApiGrounding ? "ApiProbeSourceFile" : "SourceFile",
                sourcePath,
                new
                {
                    evidenceRefs = new[] { evidenceRef },
                    tool = descriptor.StableName,
                    entrypointPath = isEntrypoint ? sourcePath : null,
                    extension = Path.GetExtension(sourcePath)
                },
                now));
        }

        if (ContainsAny(descriptor.StableName, "inspect_nu_get_package_api")
            && TryReadPackageId(argumentsJson, text) is { } metadataPackageId)
        {
            var metadataVersion = TryReadPackageVersion(argumentsJson, text);
            artifacts.Add(Create(
                taskRunId,
                "PackageApiMetadata",
                BuildPackageIdentityPath(workspacePath, metadataPackageId, metadataVersion),
                new
                {
                    packageId = metadataPackageId,
                    packageVersion = metadataVersion,
                    discoveryOnly = ConcreteApiEvidencePolicy.IsDiscoveryOnlyPackageMetadata(result.ResultForContext),
                    evidenceRefs = new[] { evidenceRef },
                    tool = descriptor.StableName
                },
                now));
        }

        if (IsPackageReferenceEvidence(descriptor, argumentsJson, text))
        {
            foreach (var package in ExtractPackageReferences(argumentsJson + " " + text)
                         .DefaultIfEmpty(TryReadPackageId(argumentsJson, text) is { } id
                             ? new PackageReferenceArtifactState(id, TryReadPackageVersion(argumentsJson, text), [evidenceRef])
                             : null)
                         .Where(package => package is not null)
                         .Cast<PackageReferenceArtifactState>()
                         .DistinctBy(package => package.PackageId, StringComparer.OrdinalIgnoreCase)
                         .Take(20))
            {
                artifacts.Add(Create(
                    taskRunId,
                    "PackageReference",
                    package.PackageId,
                    new
                    {
                        packageId = package.PackageId,
                        packageVersion = package.Version,
                        evidenceRefs = package.EvidenceRefs.Count == 0 ? new[] { evidenceRef } : package.EvidenceRefs,
                        tool = descriptor.StableName
                    },
                    now));
            }
        }

        var resolvedAssemblies = ContainsAny(argumentsJson, "project.assets.json")
            ? NuGetAssemblyResolver.Resolve(result.FullResult)
            : [];
        if (resolvedAssemblies.Count == 0 && ContainsAny(argumentsJson, "project.assets.json"))
        {
            resolvedAssemblies = NuGetAssemblyResolver.Resolve(result.ResultForContext);
        }
        if (resolvedAssemblies.Count > 0)
        {
            var assetsPath = ExtractWindowsPaths(argumentsJson)
                                 .FirstOrDefault(path => path.EndsWith("project.assets.json", StringComparison.OrdinalIgnoreCase))
                             ?? BuildWorkspaceIdentityPath(workspacePath, "project.assets.json");
            artifacts.Add(Create(
                taskRunId,
                "AssemblyResolution",
                assetsPath,
                new
                {
                    assetsPath,
                    assemblyPaths = resolvedAssemblies.Select(item => item.FullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                    assemblies = resolvedAssemblies,
                    evidenceRefs = new[] { evidenceRef },
                    tool = descriptor.StableName
                },
                now));
        }

        var rejectedApiFacts = ApiFailureFactExtractor.Extract(text);
        if (rejectedApiFacts.Count > 0)
        {
            artifacts.Add(Create(
                taskRunId,
                "RejectedApiFacts",
                TryFindProjectPath(text, argumentsJson)
                ?? BuildWorkspaceIdentityPath(workspacePath, "rejected-api-facts"),
                new
                {
                    facts = rejectedApiFacts,
                    evidenceRefs = new[] { evidenceRef },
                    tool = descriptor.StableName
                },
                now));
        }

        if (ConcreteApiEvidencePolicy.IsLocalExactApiEvidence(
                descriptor.StableName,
                argumentsJson,
                result.ResultForContext))
        {
            artifacts.Add(Create(
                taskRunId,
                "ApiFacts",
                TryReadAssemblyPath(argumentsJson)
                ?? BuildWorkspaceIdentityPath(workspacePath, "verified-api-facts"),
                new
                {
                    packageId = TryReadPackageId(argumentsJson, text) ?? "unknown",
                    packageVersion = TryReadPackageVersion(argumentsJson, text) ?? "unknown",
                    verifiedTypes = ExtractApiFacts(text, "type"),
                    verifiedMembers = ExtractApiFacts(text, "member"),
                    evidenceRefs = new[] { evidenceRef },
                    tool = descriptor.StableName
                },
                now));
        }

        if (ContainsAny(descriptor.StableName, "dotnet_build", "run_cmd", "run_power_shell")
            && ContainsAny(text, "dotnet build", "Build succeeded", "build succeeded"))
        {
            artifacts.Add(Create(
                taskRunId,
                "BuildOutput",
                descriptor.StableName,
                new { evidenceRefs = new[] { evidenceRef }, summary = Truncate(result.ResultForContext, 1000) },
                now));
        }

        if (ContainsAny(descriptor.StableName, "start_managed_process", "run_dot_net_project", "managed_process"))
        {
            artifacts.Add(Create(
                taskRunId,
                "RuntimeProcess",
                descriptor.StableName,
                new { evidenceRefs = new[] { evidenceRef }, summary = Truncate(result.ResultForContext, 1000) },
                now));
        }

        if (DetectNestedProjectPollution(text) is { } nested)
        {
            artifacts.Add(Create(
                taskRunId,
                "NestedProjectState",
                nested.NestedProjectPaths.FirstOrDefault() ?? "nested-project-pollution",
                new
                {
                    nested.HasNestedProjectPollution,
                    nested.NestedProjectPaths,
                    nested.Reason,
                    evidenceRefs = new[] { evidenceRef },
                    tool = descriptor.StableName
                },
                now));
        }

        return artifacts;
    }

    private static TaskArtifact Create(
        string taskRunId,
        string artifactType,
        string canonicalPath,
        object metadata,
        DateTimeOffset now)
    {
        var normalizedPath = NormalizePathOrIdentity(canonicalPath);
        return new TaskArtifact(
            "artifact-" + Guid.NewGuid().ToString("N"),
            taskRunId,
            artifactType,
            normalizedPath,
            JsonSerializer.Serialize(metadata, AgentJson.Options),
            true,
            now,
            now);
    }

    private static string? TryFindProjectPath(string text, string argumentsJson)
    {
        foreach (var propertyName in new[] { "targetPath", "projectPath", "projectFilePath", "path" })
        {
            var direct = TryReadRootString(argumentsJson, propertyName);
            if (!string.IsNullOrWhiteSpace(direct)
                && direct.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                return direct;
            }
        }

        var match = ProjectFilePathRegex.Match(argumentsJson + " " + text);
        return match.Success ? match.Value : null;
    }

    private static IEnumerable<string> ExtractWindowsPaths(string text)
    {
        foreach (System.Text.RegularExpressions.Match match in WindowsPathRegex.Matches(text))
        {
            yield return match.Value;
        }
    }

    private static bool IsPackageReferenceEvidence(
        McpToolDescriptor descriptor,
        string argumentsJson,
        string text)
    {
        var request = descriptor.StableName + " " + argumentsJson;
        return ContainsAny(
                   request,
                   "nu_get_add_package",
                   "dotnet add package",
                   "nu_get_list_packages",
                   "dotnet list package",
                   "inspect_dot_net_project")
               || ContainsAny(text, "<PackageReference", "\"packageReferences\":");
    }

    private static string BuildPackageIdentityPath(
        string? workspacePath,
        string packageId,
        string? version)
        => BuildWorkspaceIdentityPath(
            workspacePath,
            "package-api-" + SanitizePathPart(packageId) + "-" + SanitizePathPart(version ?? "unspecified"));

    private static string BuildWorkspaceIdentityPath(string? workspacePath, string name)
    {
        var root = string.IsNullOrWhiteSpace(workspacePath) || !Path.IsPathFullyQualified(workspacePath)
            ? Path.GetTempPath()
            : workspacePath;
        try
        {
            return Path.GetFullPath(Path.Combine(root, ".llama-agent", SanitizePathPart(name)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Path.Combine(Path.GetTempPath(), ".llama-agent", SanitizePathPart(name));
        }
    }

    private static string SanitizePathPart(string value)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        return new string(value.Select(character => invalid.Contains(character) ? '_' : character).ToArray());
    }

    private static string? TryReadAssemblyPath(string argumentsJson)
    {
        var direct = TryReadRootString(argumentsJson, "assemblyPath")
                     ?? TryReadRootString(argumentsJson, "path");
        return !string.IsNullOrWhiteSpace(direct)
               && direct.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? direct
            : null;
    }

    private static string? TryReadPackageId(string argumentsJson, string text)
    {
        var direct = TryReadRootString(argumentsJson, "packageId")
                     ?? TryReadRootString(argumentsJson, "package");
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        var match = System.Text.RegularExpressions.Regex.Match(
            text,
            @"(?:dotnet\s+add\s+package|PackageReference\s+Include=)[""'\s]*(?<id>[A-Za-z0-9_.-]+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return match.Success ? match.Groups["id"].Value : null;
    }

    private static string? TryReadPackageVersion(string argumentsJson, string text)
    {
        var direct = TryReadRootString(argumentsJson, "version")
                     ?? TryReadRootString(argumentsJson, "packageVersion");
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        var match = System.Text.RegularExpressions.Regex.Match(
            text,
            @"(?:--version|Version=)[""'\s]*(?<version>[0-9A-Za-z_.-]+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return match.Success ? match.Groups["version"].Value : null;
    }

    private static string? TryReadTargetFramework(string text)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            text,
            @"<TargetFrameworks?>\s*(?<tfm>[^<;\s]+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return match.Success ? match.Groups["tfm"].Value.Trim() : null;
    }

    private static string? TryFindEntrypointPath(string text, string projectDirectory)
        => ExtractWindowsPaths(text)
               .FirstOrDefault(path => path.EndsWith("Program.cs", StringComparison.OrdinalIgnoreCase))
           ?? (string.IsNullOrWhiteSpace(projectDirectory) ? null : Path.Combine(projectDirectory, "Program.cs"));

    private static IReadOnlyList<PackageReferenceArtifactState> ExtractPackageReferences(string text)
        => System.Text.RegularExpressions.Regex.Matches(
                text,
                @"PackageReference\s+Include=[""'](?<id>[^""']+)[""'](?:[^>]*Version=[""'](?<version>[^""']+)[""'])?|dotnet\s+add\s+package\s+(?<cliId>[A-Za-z0-9_.-]+)(?:\s+--version\s+(?<cliVersion>[0-9A-Za-z_.-]+))?",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)
            .Select(match =>
            {
                var id = match.Groups["id"].Success ? match.Groups["id"].Value : match.Groups["cliId"].Value;
                var version = match.Groups["version"].Success ? match.Groups["version"].Value :
                    match.Groups["cliVersion"].Success ? match.Groups["cliVersion"].Value : null;
                return new PackageReferenceArtifactState(id, version, []);
            })
            .Where(package => !string.IsNullOrWhiteSpace(package.PackageId))
            .DistinctBy(package => package.PackageId, StringComparer.OrdinalIgnoreCase)
            .Take(50)
            .ToArray();

    private static NestedProjectArtifactState? DetectNestedProjectPollution(string text)
    {
        var projectPaths = ExtractWindowsPaths(text)
            .Where(path => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var nestedPaths = projectPaths
            .Where(path => projectPaths.Any(parent =>
                !string.Equals(parent, path, StringComparison.OrdinalIgnoreCase)
                && path.StartsWith(
                    Path.GetDirectoryName(parent)?.TrimEnd('\\') + "\\",
                    StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        if (nestedPaths.Length == 0
            && !ContainsAny(text, "nested project", "same-name nested project", "polluted by a same-name nested project"))
        {
            return null;
        }

        return new NestedProjectArtifactState(
            true,
            nestedPaths,
            "Detected nested project state from tool output or artifact validation.");
    }

    private static IReadOnlyList<string> ExtractApiFacts(string text, string label)
    {
        var fragments = text.Split(['\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return fragments
            .Where(fragment => fragment.Contains(label, StringComparison.OrdinalIgnoreCase)
                               || fragment.Contains('.', StringComparison.Ordinal))
            .Select(fragment => Truncate(fragment, 160))
            .Distinct(StringComparer.Ordinal)
            .Take(50)
            .ToArray();
    }

    private static string? TryReadRootString(string argumentsJson, string propertyName)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty(propertyName, out var node)
                   && node.ValueKind == JsonValueKind.String
                ? node.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string NormalizePathOrIdentity(string value)
    {
        try
        {
            return Path.GetFullPath(value);
        }
        catch (ArgumentException)
        {
            return value;
        }
        catch (NotSupportedException)
        {
            return value;
        }
    }

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    private static string Truncate(string value, int maximumLength)
        => value.Length <= maximumLength ? value : value[..maximumLength];

    private static readonly System.Text.RegularExpressions.Regex ProjectFilePathRegex = new(
        @"[A-Za-z]:\\(?:[^\\/:*?""<>|\r\n`]+\\)*[^\\/:*?""<>|\r\n`]*?\.csproj",
        System.Text.RegularExpressions.RegexOptions.Compiled
        | System.Text.RegularExpressions.RegexOptions.CultureInvariant
        | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static readonly System.Text.RegularExpressions.Regex WindowsPathRegex = new(
        @"[A-Za-z]:\\(?:[^\\/:*?""<>|\r\n`]+\\)*[^\\/:*?""<>|\r\n`]+",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
}
