using LlamaAgent.Application.Planning;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Tools;

public interface IToolSelector
{
    IReadOnlyList<McpToolDescriptor> SelectRelevantTools(
        ActiveTaskState state,
        PlanStep step,
        IReadOnlyList<McpToolDescriptor> availableTools);

    int DetermineToolSchemaBudget(ActiveTaskState state, PlanStep step);
}

public sealed class ToolSelector : IToolSelector
{
    public IReadOnlyList<McpToolDescriptor> SelectRelevantTools(
        ActiveTaskState state,
        PlanStep step,
        IReadOnlyList<McpToolDescriptor> availableTools)
    {
        var stepKind = new PlanStepKindClassifier().Classify(step);
        var budget = DetermineToolSchemaBudget(state, stepKind);
        var preferredFamilies = PreferredToolFamilies(stepKind);
        var preferredCapabilities = PreferredCapabilities(stepKind);
        if (preferredFamilies.Count == 0 && preferredCapabilities.Count == 0)
        {
            return availableTools
                .OrderBy(tool => tool.InputSchemaJson.Length)
                .Take(budget)
                .ToArray();
        }

        var hasPreferredWebResearchTool = stepKind is PlanStepKind.WebResearch or PlanStepKind.DependencyResearch or PlanStepKind.ApiGrounding
                                          && availableTools.Any(IsPreferredWebResearchTool);
        var ranked = availableTools
            .Select(tool => new
            {
                Tool = tool,
                Score = Score(
                    tool,
                    preferredFamilies,
                    preferredCapabilities,
                    stepKind,
                    hasPreferredWebResearchTool)
            })
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Tool.Cost)
            .ThenBy(item => item.Tool.Latency)
            .ThenBy(item => item.Tool.InputSchemaJson.Length)
            .ThenBy(item => item.Tool.StableName, StringComparer.Ordinal)
            .Where(item => item.Score > 0)
            .Select(item => item.Tool)
            .ToArray();

        if (ranked.Length == 0)
        {
            return availableTools.Take(budget).ToArray();
        }

        return EnsureRequiredToolCoverage(step, stepKind, availableTools, ranked, budget);
    }

    public int DetermineToolSchemaBudget(ActiveTaskState state, PlanStep step)
        => DetermineToolSchemaBudget(state, new PlanStepKindClassifier().Classify(step));

    private static int DetermineToolSchemaBudget(ActiveTaskState state, PlanStepKind stepKind)
        => stepKind switch
        {
            PlanStepKind.ScaffoldProject => 12,
            PlanStepKind.WebResearch => 6,
            PlanStepKind.DependencyResearch => 12,
            PlanStepKind.AddDependency => 10,
            PlanStepKind.ApiGrounding => 9,
            PlanStepKind.Build => 8,
            PlanStepKind.RuntimeVerify => 12,
            PlanStepKind.ArtifactInspect => 8,
            PlanStepKind.Cleanup => 8,
            PlanStepKind.FinalReport => 6,
            _ => state.Steps.Count > 8 ? 10 : 12
        };

    private static IReadOnlyList<McpToolDescriptor> EnsureRequiredToolCoverage(
        PlanStep step,
        PlanStepKind stepKind,
        IReadOnlyList<McpToolDescriptor> availableTools,
        IReadOnlyList<McpToolDescriptor> rankedTools,
        int budget)
    {
        var selected = new List<McpToolDescriptor>(budget);

        if (stepKind == PlanStepKind.Build && LooksLikeEmbeddedBuild(step))
        {
            AddBest(
                availableTools
                    .Where(tool => ContainsAny(tool.StableName, "build_stm32_project"))
                    .OrderBy(tool => tool.InputSchemaJson.Length)
                    .ThenBy(tool => tool.StableName, StringComparer.Ordinal));
            AddBest(
                availableTools
                    .Where(tool => ContainsAny(tool.StableName, "detect_build_system"))
                    .OrderBy(tool => tool.InputSchemaJson.Length)
                    .ThenBy(tool => tool.StableName, StringComparer.Ordinal));
        }

        if (stepKind == PlanStepKind.ArtifactInspect)
        {
            // Exact local artifact inspection should start with the narrowest direct text read.
            // Broad project/entry-point discovery is retained only as a fallback.
            AddBest(
                availableTools
                    .Where(tool => ContainsAny(tool.StableName, "read_text_file"))
                    .OrderBy(tool => tool.InputSchemaJson.Length)
                    .ThenBy(tool => tool.StableName, StringComparer.Ordinal));
            AddBest(
                availableTools
                    .Where(tool => ContainsAny(tool.StableName, "read_text_range", "search_text_in_files"))
                    .OrderBy(tool => tool.InputSchemaJson.Length)
                    .ThenBy(tool => tool.StableName, StringComparer.Ordinal));
        }

        if (stepKind is PlanStepKind.WebResearch or PlanStepKind.DependencyResearch or PlanStepKind.ApiGrounding)
        {
            AddBest(
                availableTools
                    .Where(IsPreferredWebResearchTool)
                    .OrderByDescending(ResearchToolPreferenceBonus)
                    .ThenBy(tool => tool.InputSchemaJson.Length)
                    .ThenBy(tool => tool.StableName, StringComparer.Ordinal));
        }

        if (stepKind == PlanStepKind.DependencyResearch)
        {
            AddBest(
                availableTools
                    .Where(IsPackageDiscoveryOrInspectionTool)
                    .OrderByDescending(PackageToolPreferenceBonus)
                    .ThenBy(tool => tool.InputSchemaJson.Length)
                    .ThenBy(tool => tool.StableName, StringComparer.Ordinal));
        }

        if (stepKind == PlanStepKind.AddDependency)
        {
            AddBest(
                availableTools
                    .Where(IsPackageAcquisitionTool)
                    .OrderBy(tool => tool.InputSchemaJson.Length)
                    .ThenBy(tool => tool.StableName, StringComparer.Ordinal));
            AddBest(
                availableTools
                    .Where(IsPackageVerificationTool)
                    .OrderBy(tool => tool.InputSchemaJson.Length)
                    .ThenBy(tool => tool.StableName, StringComparer.Ordinal));
        }

        if (stepKind == PlanStepKind.ApiGrounding)
        {
            // Recovery completion requires both Internet evidence and exact inspection of the
            // actual installed assembly API (or a compile probe). Best-effort package metadata
            // is discovery-only and must not crowd the exact inspectors out.
            AddBest(
                availableTools
                    .Where(IsConcreteApiInspectionTool)
                    .OrderByDescending(ApiInspectionPreferenceBonus)
                    .ThenBy(tool => tool.InputSchemaJson.Length)
                    .ThenBy(tool => tool.StableName, StringComparer.Ordinal));

            AddBest(
                availableTools
                    .Where(IsAssemblyPathDiscoveryTool)
                    .OrderByDescending(AssemblyPathDiscoveryPreferenceBonus)
                    .ThenBy(tool => tool.InputSchemaJson.Length)
                    .ThenBy(tool => tool.StableName, StringComparer.Ordinal));

            if (!selected.Any(IsConcreteApiInspectionTool))
            {
                AddBest(
                    availableTools
                        .Where(IsMinimalApiProbeTool)
                        .OrderBy(tool => tool.InputSchemaJson.Length)
                        .ThenBy(tool => tool.StableName, StringComparer.Ordinal));
            }
        }

        foreach (var tool in rankedTools)
        {
            Add(tool);
            if (selected.Count >= budget)
            {
                break;
            }
        }

        return selected.Take(budget).ToArray();

        void AddBest(IEnumerable<McpToolDescriptor> candidates)
        {
            var candidate = candidates.FirstOrDefault();
            if (candidate is not null)
            {
                Add(candidate);
            }
        }

        void Add(McpToolDescriptor tool)
        {
            if (selected.Count >= budget
                || selected.Any(existing => string.Equals(
                    existing.StableName,
                    tool.StableName,
                    StringComparison.Ordinal)))
            {
                return;
            }

            selected.Add(tool);
        }
    }

    private static IReadOnlyList<string> PreferredCapabilities(PlanStepKind stepKind)
        => stepKind switch
        {
            PlanStepKind.ScaffoldProject => ["project.scaffold", "filesystem.write", "project.inspect"],
            PlanStepKind.WebResearch => ["web.search", "web.open", "web.extract"],
            PlanStepKind.DependencyResearch => ["web.search", "web.open", "web.extract", "package.search", "package.inspect"],
            PlanStepKind.AddDependency => ["package.add", "dotnet.restore", "package.inspect", "project.inspect"],
            PlanStepKind.ApiGrounding => ["assembly.inspect", "package.inspect", "web.search", "web.open", "filesystem.read", "project.inspect", "dotnet.build"],
            PlanStepKind.Implement => ["filesystem.read", "filesystem.write"],
            PlanStepKind.Build => ["dotnet.build", "dotnet.test", "source.compile", "command.execute"],
            PlanStepKind.RuntimeVerify => ["dotnet.run", "process.start", "process.read", "process.input", "process.wait", "process.stop"],
            PlanStepKind.ArtifactInspect => ["filesystem.read", "project.inspect", "package.inspect", "assembly.inspect"],
            PlanStepKind.Cleanup => ["filesystem.delete", "filesystem.write", "command.execute"],
            PlanStepKind.FinalReport => ["filesystem.read", "project.inspect"],
            _ => []
        };

    private static IReadOnlyList<string> PreferredToolFamilies(PlanStepKind stepKind)
        => stepKind switch
        {
            PlanStepKind.ScaffoldProject => ["create_dot_net_project", "create_directory", "inspect_dot_net_project", "read_text_file"],
            PlanStepKind.WebResearch => ["web_search_duck_duck_go", "web_research_duck_duck_go", "web_research_parallel", "web_open_url", "web_extract_links", "search_web", "internet", "open_url"],
            PlanStepKind.DependencyResearch => ["web_search_duck_duck_go", "web_research_duck_duck_go", "web_research_parallel", "web_open_url", "web_extract_links", "search_nu_get", "search_nu_get_package_versions", "inspect_nu_get_package_api", "dotnet package search", "inspect_dot_net_assembly_public_api", "inspect_dot_net_assembly_metadata", "web", "open_url", "search_web", "internet", "run_cmd", "run_power_shell"],
            PlanStepKind.AddDependency => ["nu_get_add_package", "add_nu_get_package", "add_dot_net_package", "install_package", "inspect_dot_net_project", "nu_get_list_packages", "dotnet_restore", "read_text_file", "run_cmd", "run_power_shell"],
            PlanStepKind.ApiGrounding => ["inspect_dot_net_assembly_public_api", "inspect_dot_net_assembly_metadata", "read_text_file", "search_files", "list_directory", "inspect_dot_net_project", "nu_get_list_packages", "inspect_nu_get_package_api", "web_research_duck_duck_go", "web_open_url", "web_search_duck_duck_go", "dotnet_build", "run_cmd", "run_power_shell"],
            PlanStepKind.Implement => ["read_text_file", "write_text_file", "replace_text", "replace_lines", "apply_exact_patch"],
            PlanStepKind.Build => ["build_stm32_project", "detect_build_system", "dotnet_build", "rebuild_dot_net_project", "dotnet_test", "run_dot_net_tests", "ms_build", "run_cmd", "run_power_shell", "read_text_file"],
            PlanStepKind.RuntimeVerify => ["start_managed_process", "read_managed_process", "send_managed", "wait_managed", "stop_managed", "run_dot_net_project"],
            PlanStepKind.ArtifactInspect => ["inspect", "read_text_file", "list_directory", "search_files"],
            PlanStepKind.Cleanup => ["delete", "move", "rename", "run_cmd", "run_power_shell", "list_directory"],
            PlanStepKind.FinalReport => ["read_text_file", "inspect", "list_directory"],
            _ => []
        };

    private static int Score(
        McpToolDescriptor tool,
        IReadOnlyList<string> preferredFamilies,
        IReadOnlyList<string> preferredCapabilities,
        PlanStepKind stepKind,
        bool hasPreferredWebResearchTool)
    {
        var text = tool.StableName + " " + tool.Description;
        var score = preferredCapabilities.Count(capability =>
            tool.EffectiveCapabilities.Contains(capability, StringComparer.Ordinal)) * 1000;
        score += preferredFamilies.Count(family =>
            text.Contains(family, StringComparison.OrdinalIgnoreCase)) * 10;
        if (score > 0)
        {
            score += tool.Cost switch
            {
                McpToolCost.Low => 6,
                McpToolCost.Medium => 3,
                _ => 0
            };
            score += tool.Latency switch
            {
                McpToolLatency.Low => 3,
                McpToolLatency.Medium => 1,
                _ => 0
            };
        }
        if (stepKind is PlanStepKind.Build && tool.IsReadOnly)
        {
            score -= 2;
        }
        if ((stepKind is PlanStepKind.WebResearch or PlanStepKind.DependencyResearch or PlanStepKind.ApiGrounding)
            && tool.StableName.Contains("search_files", StringComparison.OrdinalIgnoreCase))
        {
            score -= 8;
        }
        if (stepKind is PlanStepKind.WebResearch or PlanStepKind.DependencyResearch or PlanStepKind.ApiGrounding)
        {
            score += ResearchToolPreferenceBonus(tool);
            if (stepKind is PlanStepKind.DependencyResearch or PlanStepKind.ApiGrounding)
            {
                score += PackageToolPreferenceBonus(tool);
            }
            if (stepKind == PlanStepKind.ApiGrounding)
            {
                score += ApiInspectionPreferenceBonus(tool);
                score += AssemblyPathDiscoveryPreferenceBonus(tool);
            }
            if (hasPreferredWebResearchTool
                && tool.StableName.Contains("google", StringComparison.OrdinalIgnoreCase)
                && !tool.StableName.Contains("duck", StringComparison.OrdinalIgnoreCase))
            {
                score -= 100;
            }
        }
        if (tool.IsReadOnly && score > 0)
        {
            score += 1;
        }
        return score;
    }

    private static int ResearchToolPreferenceBonus(McpToolDescriptor tool)
    {
        var name = tool.StableName;
        if (ContainsAny(name, "web_search_duck_duck_go", "web_search_duck", "duck_duck_go", "duckduckgo"))
        {
            return 150;
        }
        if (ContainsAny(name, "web_research_duck_duck_go", "web_research_duck"))
        {
            return 145;
        }
        if (ContainsAny(name, "web_research_parallel"))
        {
            return 130;
        }
        if (ContainsAny(name, "web_open_url", "open_url"))
        {
            return 110;
        }
        if (ContainsAny(name, "web_extract_links", "extract_links"))
        {
            return 100;
        }
        if (ContainsAny(name, "search_web", "internet"))
        {
            return 90;
        }
        if (ContainsAny(name, "web_search_", "web_research_"))
        {
            return 85;
        }
        return 0;
    }

    private static int PackageToolPreferenceBonus(McpToolDescriptor tool)
    {
        var name = tool.StableName;
        if (ContainsAny(name, "inspect_nu_get_package_api"))
        {
            return 100;
        }
        if (ContainsAny(name, "search_nu_get_package_versions"))
        {
            return 90;
        }
        if (ContainsAny(name, "search_nu_get", "nuget_search", "package_search", "dotnet_package_search"))
        {
            return 80;
        }
        if (ContainsAny(name, "nu_get_list_packages", "nuget_list_packages"))
        {
            return 70;
        }
        return 0;
    }

    private static int ApiInspectionPreferenceBonus(McpToolDescriptor tool)
    {
        var name = tool.StableName;
        if (ContainsAny(name, "inspect_dot_net_assembly_public_api"))
        {
            return 260;
        }
        if (ContainsAny(name, "inspect_dot_net_assembly_metadata"))
        {
            return 250;
        }
        if (ContainsAny(name, "inspect_nu_get_package_api"))
        {
            return 80;
        }
        return 0;
    }

    private static int AssemblyPathDiscoveryPreferenceBonus(McpToolDescriptor tool)
    {
        var name = tool.StableName;
        if (ContainsAny(name, "read_text_file"))
        {
            return 130;
        }
        if (ContainsAny(name, "search_files", "list_directory"))
        {
            return 110;
        }
        if (ContainsAny(name, "inspect_dot_net_project", "nu_get_list_packages"))
        {
            return 100;
        }
        return 0;
    }

    private static bool IsPackageAcquisitionTool(McpToolDescriptor tool)
        => HasCapability(tool, "package.add")
           || ContainsAny(
               tool.StableName,
               "nu_get_add_package",
               "add_nu_get_package",
               "add_dot_net_package",
               "install_package");

    private static bool IsPackageVerificationTool(McpToolDescriptor tool)
        => HasAnyCapability(tool, "package.inspect", "project.inspect", "dotnet.restore")
           || ContainsAny(
               tool.StableName,
               "inspect_dot_net_project",
               "nu_get_list_packages",
               "nuget_list_packages");

    private static bool IsPreferredWebResearchTool(McpToolDescriptor tool)
        => tool.EffectiveCapabilities.Any(capability => capability.StartsWith("web.", StringComparison.Ordinal))
           || ResearchToolPreferenceBonus(tool) > 0;

    private static bool IsPackageDiscoveryOrInspectionTool(McpToolDescriptor tool)
        => HasAnyCapability(tool, "package.search", "package.inspect")
           || PackageToolPreferenceBonus(tool) > 0;

    private static bool IsConcreteApiInspectionTool(McpToolDescriptor tool)
        => HasCapability(tool, "assembly.inspect")
           || ContainsAny(
               tool.StableName,
               "inspect_dot_net_assembly_public_api",
               "inspect_dot_net_assembly_metadata");

    private static bool IsAssemblyPathDiscoveryTool(McpToolDescriptor tool)
        => HasAnyCapability(tool, "filesystem.read", "project.inspect", "package.inspect")
           || ContainsAny(
               tool.StableName,
               "read_text_file",
               "search_files",
               "list_directory",
               "inspect_dot_net_project",
               "nu_get_list_packages");

    private static bool IsMinimalApiProbeTool(McpToolDescriptor tool)
        => !tool.IsReadOnly
           && (HasAnyCapability(tool, "dotnet.build", "source.compile", "command.execute")
               || ContainsAny(
                   tool.StableName,
                   "dotnet_build",
                   "rebuild_dot_net_project",
                   "run_cmd",
                   "run_power_shell"));

    private static bool HasCapability(McpToolDescriptor tool, string capability)
        => tool.EffectiveCapabilities.Contains(capability, StringComparer.Ordinal);

    private static bool HasAnyCapability(McpToolDescriptor tool, params string[] capabilities)
        => capabilities.Any(capability => HasCapability(tool, capability));

    private static bool LooksLikeEmbeddedBuild(PlanStep step)
    {
        var text = step.Title + " " + step.Objective + " " + step.SuccessCriteriaJson;
        return ContainsAny(
            text,
            "stm32",
            "cubeide",
            "arm-none-eabi",
            "firmware",
            "embedded",
            "makefile",
            ".ioc");
    }

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}
